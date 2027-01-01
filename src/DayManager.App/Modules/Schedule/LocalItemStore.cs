using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// <see cref="IItemStore"/> 的「本机数据库」实现：一行一层转给 <see cref="ItemRepository"/>。
///
/// 【为什么不做任何额外处理】
/// 这一层现在只是"留口子"，不是"加逻辑"。它一旦开始做业务判断，
/// 桌面版和将来的手机版就会各有一套规则，两边行为不一致而且都不报错。
/// 规则只能待在 Data / Core 那一层（只有一份），这里只负责转手。
/// </summary>
public sealed class LocalItemStore(ItemRepository items, DayClock clock) : IItemStore
{
    // 【日界为什么在这一层补】界面只知道"我要看哪一天"，不知道"今天算到几点"；
    // 日界是进程级的设置，问 DayClock 就是唯一答案。让它跟着每个读清单的调用一起下去，
    // 清单里的"逾期滚入 / 跳过是否生效"才会和日程页显示的"今天"是同一个口径。
    public Task<List<Item>> GetDayListAsync(DateOnly day, CancellationToken ct = default) =>
        items.GetDayListAsync(day, clock.StartHour, ct);

    public Task<List<Item>> GetSkippedOnAsync(DateOnly day, CancellationToken ct = default) =>
        items.GetSkippedOnAsync(day, clock.StartHour, ct);

    public Task<List<Item>> GetFloatingDeadlinesAsync(
        DateOnly today, int dayStartHour = 0, CancellationToken ct = default) =>
        items.GetFloatingDeadlinesAsync(today, dayStartHour, ct);

    public Task<List<Item>> SearchAsync(string text, CancellationToken ct = default) =>
        items.SearchAsync(text, ct);

    public Task<int> EnsureDailyInstancesAsync(DateOnly today, CancellationToken ct = default) =>
        items.EnsureDailyInstancesAsync(today, ct);

    public Task<Item> AddToDayAsync(string title, DateOnly day, TimeSpan? startTime = null,
        TimeSpan? endTime = null, CompletionMode? completionMode = null,
        string? rrule = null, CancellationToken ct = default) =>
        items.AddToDayAsync(title, day, startTime, endTime, ct, completionMode, rrule: rrule);

    public Task<Item> AddDeadlineAsync(string title, DateOnly deadline, CancellationToken ct = default) =>
        items.AddDeadlineAsync(title, deadline, ct);

    public Task<Item> AddContainerAsync(string title, DateOnly? dueDay = null,
        Guid? parentTaskId = null, Guid? projectId = null, CancellationToken ct = default) =>
        items.AddContainerAsync(title, dueDay, parentTaskId, projectId, ct);

    public Task<Item> AddAsync(string title, Guid? projectId = null, Guid? parentTaskId = null,
        ItemShape? shape = null, bool keepNoDueAt = false, CancellationToken ct = default) =>
        items.AddAsync(title, null, null, projectId, ct, shape,
            parentTaskId: parentTaskId, keepNoDueAt: keepNoDueAt);

    public Task<Item?> SetStatusAsync(Guid id, ItemStatus status, string? skipReason = null,
        CancellationToken ct = default) =>
        items.SetStatusAsync(id, status, skipReason, ct);

    // 【2026-12-22 Q1】不开计时、只改状态；只放行 Pending→InProgress（Done/Skipped/Abandoned 返回 null）。
    public Task<Item?> MarkInProgressOnlyAsync(Guid id, CancellationToken ct = default) =>
        items.MarkInProgressOnlyAsync(id, ct);

    // 【2026-12-23 接回计时】「进行中 = 开始计时」的统一入口；转发给仓储，规则只在 Data 层一份。
    public Task<Item?> EnsureCountingAsync(Guid id, CancellationToken ct = default) =>
        items.EnsureCountingAsync(id, ct);

    public Task<Item?> RescheduleAsync(Guid id, DateOnly day, TimeSpan? time = null,
        CancellationToken ct = default) =>
        items.RescheduleAsync(id, day, time, ct);

    public Task<Item?> BumpDeferCountAsync(Guid id, CancellationToken ct = default) =>
        items.BumpDeferCountAsync(id, ct);

    public Task<Item?> ToggleStartPauseAsync(Guid id, CancellationToken ct = default) =>
        items.ToggleStartPauseAsync(id, ct);

    public Task<Item?> ToggleDoneAsync(Guid id, CancellationToken ct = default) =>
        items.ToggleDoneAsync(id, ct);

    public Task<Item?> UpdateDetailsAsync(Guid id, string title, string? notes,
        int? estimateMinutes, Priority priority, CancellationToken ct = default) =>
        items.UpdateDetailsAsync(id, title, notes, estimateMinutes, priority, ct);

    public Task<Item?> SetProgressNoteAsync(Guid id, string? note, CancellationToken ct = default) =>
        items.SetProgressNoteAsync(id, note, ct);

    public Task<Item?> SaveScheduleAsync(Guid id, DateOnly day, TimeSpan? startTime, TimeSpan? endTime,
        ItemShape shape, bool daily, string? rrule = null, CancellationToken ct = default) =>
        items.SaveScheduleAsync(id, day, startTime, endTime, shape, daily, rrule, ct);

    public Task<Item?> AddRetroactiveMinutesAsync(Guid id, int minutes, CancellationToken ct = default) =>
        items.AddRetroactiveMinutesAsync(id, minutes, ct);
}
