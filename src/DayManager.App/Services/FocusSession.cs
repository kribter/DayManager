using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using DayManager.Core.Proactive;
using DayManager.Data.Repositories;
using Microsoft.Maui.Dispatching;

namespace DayManager.App.Services;

/// <summary>
/// 一轮「先做 10 分钟」。每条开始的任务各有一个实例，互不顶掉。
///
/// 【为什么从 FocusSessionService 里拆出来】
/// 以前服务是单例单轮：一个 _endsAt、一个 _timer，开始第二条会把第一条顶掉。
/// 改成多轮后，每轮的倒计时、到点、收尾话各管各的，服务只负责「开一轮 / 收一轮」的簿记。
///
/// 【为什么主动停和自然到点不一样】
/// 主动停（「停」/「今天先到这」）→ 任务停止计时（暂停）；自然到点 → 任务保持进行中继续走。
/// 这是跟用户确认过的语义：10 分钟只是启动承诺，自然走完就静默升级成普通进行中。
/// </summary>
public sealed partial class FocusSession : ObservableObject, IDisposable
{
    private readonly ItemRepository _items;
    private readonly IInterventionNotifier _notifier;
    private readonly ChatRepository _chat;
    private readonly ProactiveDraftService _drafts;

    /// <summary>「今天」从日界算（草稿会按天合并）。</summary>
    private readonly DayClock _clock;

    public Guid ItemId { get; }
    public string ItemTitle { get; }
    public int Minutes { get; }

    /// <summary>到点了、正在等用户决定（继续 / 收工）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    public partial bool IsFinished { get; set; }

    /// <summary>计时中（还没到点）。</summary>
    public bool IsActive => !IsFinished;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunningText))]
    public partial string RemainingText { get; set; } = string.Empty;

    public string RunningText => $"正在做：{ItemTitle} · 剩 {RemainingText}";

    [ObservableProperty]
    public partial string PromptText { get; set; } = string.Empty;

    private DateTimeOffset _endsAt;
    private IDispatcherTimer? _timer;
    private bool _warmedUp;

    public FocusSession(
        Guid id,
        string title,
        int minutes,
        ItemRepository items,
        IInterventionNotifier notifier,
        ChatRepository chat,
        ProactiveDraftService drafts,
        DayClock clock)
    {
        ItemId = id;
        ItemTitle = title;
        Minutes = minutes;
        _items = items;
        _notifier = notifier;
        _chat = chat;
        _drafts = drafts;
        _clock = clock;
        StartRound();
    }

    /// <summary>再来一轮（到点后「再来 10 分钟」）。</summary>
    public void Continue()
    {
        StartRound();
    }

    /// <summary>现在就到点（计时中又点了一下那条任务）。</summary>
    public void FinishNow() => Finish();

    /// <summary>
    /// 主动停（计时中的「停」、到点后的「今天先到这」）：任务停止计时（暂停）。
    /// </summary>
    public async Task EndAsync()
    {
        StopTimer();

        try
        {
            // 【2026-12-23 P2-6】开轮现在走 MarkInProgressOnlyAsync（只标进行中、不开表），
            // 所以「停」不能再无条件 ToggleStartPauseAsync——那会在没计时时反向开表、开始计时。
            // 只有真的在计时（RunningSince 非空）才暂停结账；没开表就什么都不用做。
            var current = await _items.GetByIdAsync(ItemId);
            if (current is { Status: ItemStatus.InProgress, RunningSince: not null })
            {
                await _items.ToggleStartPauseAsync(ItemId);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("停 10 分钟时暂停任务", ex);
        }

        _notifier.Clear(NoticeId);
    }

    private void StartRound()
    {
        StopTimer();
        _warmedUp = false;
        IsFinished = false;
        _endsAt = DateTimeOffset.Now.AddMinutes(Minutes);
        UpdateRemainingText();

        _timer = Application.Current?.Dispatcher.CreateTimer();
        if (_timer is not null)
        {
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += OnTick;
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var remaining = _endsAt - DateTimeOffset.Now;

        if (remaining > TimeSpan.Zero)
        {
            UpdateRemainingText(remaining);

            if (!_warmedUp && remaining <= TimeSpan.FromMinutes(ProactiveDraftService.WarmupMinutes))
            {
                _warmedUp = true;
                WarmUpDraft();
            }

            return;
        }

        Finish();
    }

    private void WarmUpDraft()
    {
        var today = _clock.Today;
        var elapsed = Minutes - (int)Math.Ceiling((_endsAt - DateTimeOffset.Now).TotalMinutes);

        _drafts.WarmUp(
            DraftKey(),
            ProactiveKind.Focus,
            ItemId,
            today,
            ItemTitle,
            elapsed < 0 ? 0 : elapsed,
            Minutes);
    }

    private string DraftKey() => "focus." + ItemId.ToString("N");

    private string NoticeId => "focus." + ItemId.ToString("N");

    private void Finish()
    {
        StopTimer();

        RemainingText = "0:00";
        IsFinished = true;

        // 到点说什么，是功能的成败：先承认做了，再给下一步，"没做完"也算做到。
        // 走 AI（ProactiveDraftService），说不出来才退回本地模板。
        PromptText = _drafts.Take(DraftKey(), Array.Empty<Item>())
                     ?? $"「{ItemTitle}」已经做了 {Minutes} 分钟。"
                        + "做完了就去打个勾，没做完也已经开了头 —— 最难的就是开头那一下。";

        // 通知之前先落进对话：通知会滑走，对话不会。
        try
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _chat.AddAsync(ChatMessage.RoleAssistant, PromptText);
                    WeakReferenceMessenger.Default.Send(new ProactiveSpokeMessage());
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("保存专注到点那句话", ex);
                }
            });
        }
        catch (Exception)
        {
            // 落库失败不影响提醒本身。
        }

        _notifier.Show(
            NoticeId,
            $"{Minutes} 分钟到了",
            $"{ItemTitle} —— 做完了就去打个勾");
    }

    private void UpdateRemainingText()
    {
        UpdateRemainingText(_endsAt - DateTimeOffset.Now);
    }

    private void UpdateRemainingText(TimeSpan remaining)
    {
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        RemainingText = $"{(int)remaining.TotalMinutes}:{remaining.Seconds:00}";
    }

    private void StopTimer()
    {
        if (_timer is null)
        {
            return;
        }

        _timer.Tick -= OnTick;
        _timer.Stop();
        _timer = null;
    }

    public void Dispose() => StopTimer();
}
