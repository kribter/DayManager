using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Timer;

/// <summary>
/// 「先做 10 分钟」的簿记：开一轮、收一轮。
/// 每轮的倒计时、到点、收尾话都在 FocusSession 里，这里只管会话集合。
///
/// 【为什么能同时开多条】
/// 以前是单轮（一个 _endsAt、一个 _timer），开始第二条会把第一条顶掉。
/// 现在每条一个 FocusSession，Sessions 里同时挂多条，各自走各自的表。
/// </summary>
public sealed partial class FocusSessionService : ObservableObject, IDisposable
{
    private readonly ItemRepository _items;
    private readonly IInterventionNotifier _notifier;
    private readonly ChatRepository _chat;
    private readonly ProactiveDraftService _drafts;

    /// <summary>日界：专注收尾那句草稿算哪一天，跟全系统同一个答案。</summary>
    private readonly DayClock _clock;

    /// <summary>
    /// 一轮的时长。写死 10 分钟，不做设置项。
    ///
    /// 【为什么不给一个可以调的数字】
    /// "先做 10 分钟"这句话本身就是它的全部价值——承诺小到不好意思拒绝。
    /// 给一个可调的数字，人就会开始盘算"是不是 15 分钟更划算"，
    /// 而盘算本身就是启动成本。真要改，改这一个常量。
    /// </summary>
    public const int DefaultMinutes = 10;

    public ObservableCollection<FocusSession> Sessions { get; } = new();

    public FocusSessionService(
        ItemRepository items,
        IInterventionNotifier notifier,
        ChatRepository chat,
        ProactiveDraftService drafts,
        DayClock clock)
    {
        _items = items;
        _notifier = notifier;
        _chat = chat;
        _drafts = drafts;
        _clock = clock;
    }

    /// <summary>
    /// 开一轮。同一任务再点一下 = 到点收尾（不重复开）。
    /// </summary>
    public async Task<Item?> StartAsync(Guid id, string title, int minutes = DefaultMinutes)
    {
        var existing = Sessions.FirstOrDefault(s => s.ItemId == id);
        if (existing is not null)
        {
            existing.FinishNow();
            return null;
        }

        // 【2026-12-23 接回计时】点 10′ = 开始计时：统一走 EnsureCounting。
        //   待办 → 进行中 + StartedAt/RunningSince + 开一段；
        //   暂停中 → 继续（重设 RunningSince + 开一段）；
        //   已在计时 → 原样不动（不重复开段）。
        // 已了结 / 跳过返回 null：不复活，也不开这一轮（否则会有倒计时对着做不了的事走）。
        var updated = await _items.EnsureCountingAsync(id);
        if (updated is null)
        {
            // 【2026-12-23 补：昨天跳过又回来的条目】CanFocus 旧判据放行「Skipped 且非今天跳过」的 10′，
            // 但 EnsureCounting 对 Skipped 一律不复活（AI / 菜单 / 日程前提醒 / /status 仍守这条）。
            // 用户主动点 10′ 是明确的「我现在就要做这件事」——与点卡片走 ToggleStartPauseAsync
            // 的旧语义对齐：回读确认它确实是 Skipped 才退回 ToggleStartPauseAsync 开始计时；
            // Done / Abandoned（以及找不到、并发被改走）仍返回 null、不开轮。
            var current = await _items.GetByIdAsync(id);
            if (current is not { Status: ItemStatus.Skipped })
            {
                return null;
            }

            updated = await _items.ToggleStartPauseAsync(id);
            if (updated is null || updated.Status != ItemStatus.InProgress || updated.RunningSince is null)
            {
                // 回读之后状态又被改成了别的（比如刚好被勾完成）：没真的开表就不开这一轮。
                return null;
            }
        }

        var session = new FocusSession(id, title, minutes, _items, _notifier, _chat, _drafts, _clock);
        Sessions.Add(session);

        return updated;
    }

    /// <summary>收一轮：主动停（暂停任务）并移出集合。</summary>
    public async Task EndAsync(FocusSession session)
    {
        await session.EndAsync();
        Sessions.Remove(session);
        session.Dispose();
    }

    /// <summary>
    /// 收掉这条任务的轮（如果它在走或者在「到点了」停着）：不触发到点、不碰任务的表。
    ///
    /// 【什么时候用】到点前任务被了结或暂停：勾完成 / 跳过 / 放弃 / 删除 / 卡片点暂停 /
    /// 忘停保护自动停表（设计稿 §3.1）。这些路径已经把任务状态/表改好了，
    /// 这里只负责把倒计时和通知撤掉，绝不再调用 ToggleStartPauseAsync。
    ///
    /// 【为什么可以没有轮】多数条目没点过 10′，调用方不用先查有没有；没有就是空操作。
    /// </summary>
    public void CancelForItem(Guid itemId)
    {
        foreach (var session in Sessions.Where(s => s.ItemId == itemId).ToList())
        {
            session.Cancel();
            Sessions.Remove(session);
            session.Dispose();
        }
    }

    /// <summary>再来一轮（到点后「再来 10 分钟」）。</summary>
    public void Continue(FocusSession session)
    {
        session.Continue();
    }

    public void Dispose()
    {
        foreach (var session in Sessions)
        {
            session.Dispose();
        }

        Sessions.Clear();
    }
}
