using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using DayManager.Core.Proactive;
using DayManager.Data.Repositories;

namespace DayManager.App.Services;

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

        // 【2026-12-23 P2-6】旧入口也按 Q1 口径：只把状态标成进行中，不开表、不写计时字段。
        // 旧 SetStatusAsync(InProgress) 会写 StartedAt/RunningSince 并开 WorkSegment，等于偷偷开始计时。
        var updated = await _items.MarkInProgressOnlyAsync(id);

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
