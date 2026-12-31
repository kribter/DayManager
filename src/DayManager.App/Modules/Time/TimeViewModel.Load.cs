
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Time;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Time;

/// <summary>
/// TimeViewModel 的一部分：刷新与一次装载（取数 → 行 / 文案）。
///
/// 【为什么只留这些】
/// 2026-12-23 轻做后，这里只做一件事：
/// 按日界算区间 → 调 UsageRepository 并集口径取数 → 填充总时长 / 分类 / 排行 / 浮层目录。
/// </summary>
public partial class TimeViewModel
{
    /// <summary>
    /// 刷新一次。`quiet` 表示"后台自动刷的"，出错也不弹框——
    /// 每 20 秒弹一个错误框，比数字暂时停留在旧值烦人得多。
    /// </summary>
    private async Task RefreshAsync(bool quiet)
    {
        // 【自动刷新撞上车就跳过；手动刷新 / 切档必须等到】
        // 后台那一轮错过没关系，20 秒后还有一轮；但切「今天 / 这周」如果刚好撞上
        // 自动刷新在跑，跳过就等于「点了新档、显示旧档数据」，要等最多 20 秒才变——
        // 那不符合「切档立即刷新」。所以静默刷新用 TryEnter 语义，非静默的排队等上一轮结束。
        if (quiet)
        {
            if (!await _refreshGate.WaitAsync(0))
            {
                return;
            }
        }
        else
        {
            await _refreshGate.WaitAsync();
        }

        try
        {
            await LoadCoreAsync(quiet);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>真正干活的那一段。手动刷新走 `LoadAsync`，自动刷新和切档走这里。</summary>
    private async Task LoadCoreAsync(bool quiet)
    {
        try
        {
            // 【每次都用"此刻"现算区间与副行】
            // 两档都只指"当前"：今天 = [今天的日界, now)，这周 = [本周一的日界, now)。
            // 所以在页面上跨过 4 点日界、或周一 4 点跨到新的一周，下一轮刷新自动就对了。
            var now = DateTimeOffset.Now;
            var (start, end) = UsageReport.PeriodRange(Span, _clock, now);

            // 总时长 = 屏幕前 ∪ 任务计时（重叠只算一次）= AccountedSeconds；
            // 排行/分类的应用侧仍只来自屏幕前应用时长。
            var range = await _usage.GetRangeAsync(start, end);

            // 规则表一个应用一行，几十条顶天了。每次刷新读一遍，
            // 换来的是"刚标记完，分类/徽章/浮层立刻变"——比加一层缓存再想办法失效简单得多。
            _kindByApp = (await _rules.GetAllAsync())
                .ToDictionary(x => x.AppId, x => x.Kind, StringComparer.OrdinalIgnoreCase);

            TotalText = UsageReport.FormatDuration(range.AccountedSeconds);
            SubtitleText = UsageReport.BuildSubtitle(Span, _clock, now);
            TaskTimeNoteText = UsageReport.BuildTaskTimeNote(range);
            HasTaskTimeNote = TaskTimeNoteText.Length > 0;

            // 判空按 AccountedSeconds：只有任务计时、没开电脑的日子也有记录（不算空）。
            IsEmpty = range.AccountedSeconds == 0;

            // 分类三段：合计 = 总时长；占比为 0 的行不显示。
            Categories.Clear();
            if (!IsEmpty)
            {
                foreach (var row in BuildCategoryRows(range, _kindByApp))
                {
                    Categories.Add(row);
                }
            }

            HasCategories = Categories.Count > 0;
            HasOther = Categories.Any(x => x.Label == "其他");

            // 应用排行：只算屏幕前应用时长；前 5 + 其余一行（零头合并、全 <1 分钟也出"其余"）。
            Apps.Clear();
            if (!IsEmpty)
            {
                foreach (var row in BuildAppRows(range, _kindByApp))
                {
                    Apps.Add(row);
                }
            }

            HasApps = Apps.Count > 0;

            // 浮层用：这段时间真的用过的应用，按用时降序（range.Apps 已排好）。
            _appCatalog = range.Apps.ToList();

            // 浮层开着时（自动刷新 / 改完规则）跟着重列：时长、顺序、选中态都保持最新。
            if (IsAppRulesOpen)
            {
                RebuildAppRules(_kindByApp);
            }
        }
        catch (Exception ex)
        {
            if (!quiet)
            {
                await ReportErrorAsync(ex);
            }
            else
            {
                // 自动刷新不弹框是对的（每 20 秒弹一个框会把人赶离这一页），
                // 但"吞掉 + 不留痕"意味着失败永远找不到——落一行日志，代价几乎为零。
                CrashLogger.Write("时间页自动刷新失败", ex);
            }

            // 数字暂时停在旧值是可以接受的，下一轮还会再试。
        }
    }
}
