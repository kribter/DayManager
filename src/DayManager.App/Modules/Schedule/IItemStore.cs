using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 界面对「日程 / 待办」这一块的全部需求。
///
/// 【为什么要有这一层——手机端就在后面】
/// 现在界面是直接调 <c>ItemRepository</c> 读写本机 SQLite 的：
/// 桌面版这样最快，但这条路只在一个进程里成立。等手机端上来之后，
/// 同一份清单要么来自本机库、要么来自服务端（同步过来的），
/// 界面不该知道它从哪来。
///
/// 所以在这一层定一个**窄接口**：只列界面真正用到的动作，
/// 不照抄仓储的全部方法。以后加手机端 / 远程实现时，
/// 照着这个接口再写一个 RemoteItemStore 就是，页面一行不用改。
///
/// 【为什么不直接拿仓储接口】
/// 仓储是"数据层能给什么"，这里是"界面要什么"。两者今天恰好长得像，
/// 但仓储会一直长（同步、批量、回滚），界面不该被拖着一起长。
/// </summary>
public interface IItemStore
{
    // ---------- 读 ----------

    /// <summary>某一天的清单（今日待办 + 做完的 + 回来的跳过）。</summary>
    Task<List<Item>> GetDayListAsync(DateOnly day, CancellationToken ct = default);

    /// <summary>这一天被跳过的事（今天跳过的那一段要用）。</summary>
    Task<List<Item>> GetSkippedOnAsync(DateOnly day, CancellationToken ct = default);

    /// <summary>常驻的「只有截止日」那些事。</summary>
    Task<List<Item>> GetFloatingDeadlinesAsync(
        DateOnly today, int dayStartHour = 0, CancellationToken ct = default);

    /// <summary>搜标题 + 备注，跨日期。</summary>
    Task<List<Item>> SearchAsync(string text, CancellationToken ct = default);

    // ---------- 写 ----------

    /// <summary>补「每天」的当日实例（幂等，返回新建条数）。</summary>
    Task<int> EnsureDailyInstancesAsync(DateOnly today, CancellationToken ct = default);

    /// <summary>建一条落在某天的事（定点/定日都在这里）。</summary>
    Task<Item> AddToDayAsync(string title, DateOnly day, TimeSpan? startTime = null,
        TimeSpan? endTime = null, CompletionMode? completionMode = null,
        string? rrule = null, CancellationToken ct = default);

    /// <summary>建一条「只有截止日」的事。</summary>
    Task<Item> AddDeadlineAsync(string title, DateOnly deadline, CancellationToken ct = default);

    /// <summary>建一个容器（阶段/大任务的下级）。</summary>
    Task<Item> AddContainerAsync(string title, DateOnly? dueDay = null,
        Guid? parentTaskId = null, Guid? projectId = null, CancellationToken ct = default);

    /// <summary>通用新建（详情弹窗用；形态由调用方显式给）。</summary>
    Task<Item> AddAsync(string title, Guid? projectId = null, Guid? parentTaskId = null,
        ItemShape? shape = null, bool keepNoDueAt = false, CancellationToken ct = default);

    /// <summary>改五态（跳过时带一句原因）。</summary>
    Task<Item?> SetStatusAsync(Guid id, ItemStatus status, string? skipReason = null,
        CancellationToken ct = default);

    /// <summary>
    /// 只把状态从「待办」标成「进行中」——不开计时、不写 StartedAt / RunningSince / ActualMinutes /
    /// WorkSegment；只放行 Pending，已在进行中原样返回，Done / Skipped / Abandoned 返回 null（不复活）。
    /// 【2026-12-23 接回计时】「进行中 = 开始计时」：界面入口改走 <see cref="EnsureCountingAsync"/>；
    /// 这个方法只作为 12-22 Q1 的旧口径保留（不再被计时入口调用）。
    /// </summary>
    Task<Item?> MarkInProgressOnlyAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// 确保正在计时（2026-12-23 接回）：「进行中」的统一入口。
    /// Pending → InProgress + StartedAt/RunningSince + 开一段；暂停中 → 继续；已在计时 → 原样返回不重复开段；
    /// Done / Skipped / Abandoned → null（不复活）；找不到 → null。
    /// </summary>
    Task<Item?> EnsureCountingAsync(Guid id, CancellationToken ct = default);

    /// <summary>改期：挪到另一天（给具体几点=定点；只给日期=那天做完）。</summary>
    Task<Item?> RescheduleAsync(Guid id, DateOnly day, TimeSpan? time = null,
        CancellationToken ct = default);

    /// <summary>「到点没动」里选了今晚补 / 明天 → 被推次数 +1。</summary>
    Task<Item?> BumpDeferCountAsync(Guid id, CancellationToken ct = default);

    /// <summary>启动 ↔ 暂停。</summary>
    Task<Item?> ToggleStartPauseAsync(Guid id, CancellationToken ct = default);

    /// <summary>勾完成 / 取消完成。</summary>
    Task<Item?> ToggleDoneAsync(Guid id, CancellationToken ct = default);

    /// <summary>详情弹窗一次改标题 / 备注 / 预计用时 / 重要星标。</summary>
    Task<Item?> UpdateDetailsAsync(Guid id, string title, string? notes,
        int? estimateMinutes, Priority priority, CancellationToken ct = default);

    /// <summary>改日期 + 起止时刻（有开始时刻=定点，没有=定日）。</summary>
    /// <summary>记一句「停在哪」。传空 = 清掉。</summary>
    Task<Item?> SetProgressNoteAsync(Guid id, string? note, CancellationToken ct = default);

    Task<Item?> SaveScheduleAsync(Guid id, DateOnly day, TimeSpan? startTime, TimeSpan? endTime,
        ItemShape shape, bool daily, string? rrule = null, CancellationToken ct = default);

    /// <summary>WP4：0 分钟任务勾完成时的零摩擦 5 秒 Toast 补录专注时长。</summary>
    Task<Item?> AddRetroactiveMinutesAsync(Guid id, int minutes, CancellationToken ct = default);
}
