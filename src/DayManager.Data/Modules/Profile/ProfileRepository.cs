using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.EntityFrameworkCore;
using DayManager.Core.Common;
using DayManager.Core.Modules.Profile;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Modules.Timer;

namespace DayManager.Data.Modules.Profile;

/// <summary>
/// 画像的数据装配：从明细里捞出样本，交给 Core 的纯函数去算。
///
/// 【为什么要单独一层，而不是让客户端和后端各查一遍】
/// 画像的口径特别容易漂——窗口多少天、哪张表的哪一列算"在做事"、
/// 一条任务算哪一天。两边各写一份的话，会出现"AI 说你启动平均 20 分钟，
/// 你自己看到的页面写着 35 分钟"，而且谁都没错、只是口径不同，
/// 这种分歧极难发现。装配只写一次，两端调同一个方法。
///
/// 【为什么放在 Data 而不是 Api】
/// 后端只在被请求时才活着，时间页要自己算。放在共享层，
/// 将来的 Android 端也是同一句调用。
/// </summary>
public class ProfileRepository
{
    /// <summary>
    /// 画像看最近多少天。
    ///
    /// 【为什么不看全部历史】
    /// 三个月前的他不是现在的他。全部历史一起算的话，
    /// 一次"那阵子状态特别好"会把现在的判断拽走，
    /// 而且越攒越难被新数据推翻——那正是画像最该避免的固化。
    /// </summary>
    public const int WindowDays = 30;

    private readonly IDbContextFactory<AppDbContext> _factory;

    public ProfileRepository(IDbContextFactory<AppDbContext> factory)
    {
        _factory = factory;
    }

    /// <summary>
    /// 算出"今天为止"的画像。
    ///
    /// 【为什么日界要传进来（2026-12-05）】画像的一条任务算哪一天、
    /// 30 天窗口的起止，都按同一个日界；日界可调之后，
    /// 自己写死 0 点就会和日程页/完成率对不上——0:10 完成的事两处不同归属。
    /// </summary>
    public async Task<UserProfile> BuildAsync(
        DateOnly today, int dayStartHour = DayBoundary.DefaultStartHour, CancellationToken ct = default)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);

        await using var db = await _factory.CreateDbContextAsync(ct);

        var (from, _) = DayBoundary.RangeOf(today.AddDays(-WindowDays), hour);
        var (_, to) = DayBoundary.RangeOf(today, hour);

        var items = await db.Items
            .Where(x => x.DeletedAt == null)
            .Where(x => (x.StartAt >= from && x.StartAt < to)
                        || (x.CompletedAt >= from && x.CompletedAt < to))
            .ToListAsync(ct);

        // AsNoTracking：下面会在内存里给开段填解析出的 EndAt，读路径不写回库。
        var segments = await db.WorkSegments
            .AsNoTracking()
            .Where(x => x.DeletedAt == null)
            .Where(x => x.StartAt < to && (x.EndAt == null || x.EndAt >= from))
            .ToListAsync(ct);

        // 开段（EndAt == null）不一定是"还在走"：可能是已删 / 已停 / 已放弃却残留的段。
        // 归属任务必须**另取**：上面那个 items 查询带了日期窗口和 DeletedAt == null，
        // 已删或窗口外的任务不在里面，拿它来判定会把"已删"误当成"归属缺失"。
        // 一次批量取全（IgnoreQueryFilters），别在循环里逐条查。
        var openSegmentItemIds = segments
            .Where(x => x.EndAt is null)
            .Select(x => x.ItemId)
            .Distinct()
            .ToList();

        var openSegmentOwners = openSegmentItemIds.Count == 0
            ? new Dictionary<Guid, Item>()
            : await db.Items
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(x => openSegmentItemIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, ct);

        var usage = await db.UsageSessions
            .Where(x => x.DeletedAt == null && !x.IsEntertainment)
            // 屏幕会话的 EndAt 一定有值（会话结束时就写上了），
            // 不像计时段那样存在"还在走、右端点为空"的情况。
            .Where(x => x.StartAt < to && x.EndAt >= from)
            .ToListAsync(ct);

        var now = DateTimeOffset.Now;

        // 开段的右端按归属任务判定（2026-12-18 bug）：只有活着且 RunningSince 非空才补 now；
        // 已删停在 DeletedAt；已停却残留的停在 clamp(CompletedAt ?? UpdatedAt, StartAt, now)；
        // 归属缺失按 0 长。和 WorkSegmentRepository 用同一个 resolver，口径只有一份。
        OpenSegmentEndResolver.ResolveOpenEnds(segments, openSegmentOwners, now);

        var samples = items
            .Select(x => new WorkSample(
                PlannedStart: x.StartAt,
                ActualStart: x.StartedAt,
                EstimateMinutes: x.EstimateMinutes,
                ActualMinutes: x.ActualMinutes,
                CompletedAt: x.CompletedAt,
                Skipped: x.Status == ItemStatus.Skipped,
                SkipReason: x.SkipReason))
            .ToList();

        var days = items
            .GroupBy(x => DayOf(x, hour))
            .Select(g => new DayRate(
                g.Key,
                g.Count(x => x.Status != ItemStatus.Skipped),
                g.Count(x => x.Status == ItemStatus.Done)))
            .ToList();

        // 做事的时间 = 自己按了启动的段 + 屏幕前的非娱乐段。
        // 后者要按时长补出右端点：库里只有 StartAt + DurationSeconds，
        // 没有位置信息（这也是并集只能用起止时刻的原因）。
        var active = new List<ActiveSpan>();

        active.AddRange(segments.Select(x =>
            // resolver 已经给开段补好了右端；这里再兜底也只退到 StartAt（0 长），
            // 绝不再回退到 now——不能再让一条漏解析的开段把画像拉成"一直在做事"。
            new ActiveSpan(x.StartAt, x.EndAt ?? x.StartAt)));

        // 屏幕那段用"开始 + 净时长"补出右端点。
        // 这是近似：一次会话里不足三分钟的小空档被算成在做事了。
        // 偏差方向是"看起来更努力一点"——对"哪个小时他在动"这个用途够用，
        // 而且宁可高估也不该低估他。
        active.AddRange(usage.Select(x =>
            new ActiveSpan(x.StartAt, x.StartAt.AddSeconds(x.DurationSeconds))));

        return ProfileCalculator.Build(samples, days, active);
    }

    /// <summary>
    /// 一条任务算哪一天。
    ///
    /// 【为什么优先用计划时间，而不是完成时间】
    /// 画像问的是"安排在这一天的事，有没有在这一天动起来"。
    /// 用完成时间的话，一件拖延到第二天才做完的事会被算进第二天，
    /// 那"这一天完成率"反而变好看了——拖过去的事被记成了别人的功劳。
    /// </summary>
    private static DateOnly DayOf(Item x, int dayStartHour)
    {
        var moment = x.StartAt ?? x.CompletedAt ?? x.CreatedAt;
        return DayBoundary.Resolve(moment, dayStartHour);
    }
}
