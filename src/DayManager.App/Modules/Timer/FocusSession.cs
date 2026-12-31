using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.Maui.Dispatching;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Chat;
using DayManager.App.Modules.Proactive;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Timer;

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
    private bool _cancelled;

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

        // 【2026-12-23 接回】到点通知上的「打开」要切到对话页（那句收尾话就写在那儿）。
        // 每一轮自己订阅、按 NoticeId 过滤：多条同时走表时各管各的通知。
        _notifier.Invoked += OnNotifierInvoked;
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
            // 开轮走 EnsureCounting，任务此刻通常在计时；但用户可能从别处把表停了
            // （暂停 / 大任务页 / 忘停保护）。只有真的在计时（RunningSince 非空）才暂停结账；
            // 没在走就别反向 ToggleStartPauseAsync——那会把暂停变成开始计时。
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

    /// <summary>
    /// 收掉这一轮：停倒计时、撤掉通知，**不触发到点、也不碰任务的表**。
    ///
    /// 【什么时候用】到点前任务被了结或暂停（勾完成 / 跳过 / 放弃 / 删除 / 手动暂停 / 忘停自动停）：
    /// 这一轮直接作废。旧版只停计时器、不撤通知，等 OnTick 再 fire 一次就会对着
    /// 已经做完或已经停掉的事说「10 分钟到了」——设计稿 §3.1 明确不这么干。
    ///
    /// 【为什么不在这里暂停任务】调用方（或 ToggleDone / SetStatusAsync / AutoPause）已经改完表了；
    /// 再由这里补一刀 ToggleStartPauseAsync 会重复结账甚至反向开表。
    /// 真正的「停」（用户按「停」或「今天先到这」）走 <see cref="EndAsync"/>，那条路才暂停任务 + 问停在哪。
    /// </summary>
    public void Cancel()
    {
        _cancelled = true;
        StopTimer();
        _notifier.Invoked -= OnNotifierInvoked;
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
        // 已经被收掉/释放的轮不再触发到点（StopTimer 已退订，这是第二道保险）。
        if (_cancelled)
        {
            return;
        }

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

        // 到点：先停表（别让下一拍再进来一次），再去库里确认这条现在还在不在做。
        StopTimer();
        _ = FinishWhenStillDoingAsync();
    }

    /// <summary>
    /// 到点那一刻再确认一次：任务还「进行中且表在走」才说到点；否则这一轮静默收掉。
    ///
    /// 【为什么界面入口都收轮了，还要这道兜底】
    /// 了结 / 暂停不只发生在日程页：AI 的 set_status、/api/items/{id}/status、
    /// 大任务页的勾完成与启停、旧通知的按钮……都会把任务停下，而它们不在本类的
    /// CancelForItem 接线里。若不在到点前问一句，倒计时仍会走到 0:00 对着一件
    /// 已经做完或已经停掉的事说「10 分钟到了」——设计稿 §3.1 明确不这么干。
    /// 查库失败时照常说到点：宁可多说一句，也不要因为一次读失败吞掉用户应得的收尾。
    /// </summary>
    private async Task FinishWhenStillDoingAsync()
    {
        if (_cancelled || IsFinished)
        {
            return;
        }

        bool stillDoing;
        try
        {
            var current = await _items.GetByIdAsync(ItemId);
            stillDoing = current is { Status: ItemStatus.InProgress, RunningSince: not null };
        }
        catch (Exception ex)
        {
            CrashLogger.Write("专注到点前确认任务状态", ex);
            stillDoing = true;
        }

        // 查库这几毫秒里用户可能已经点过「10 分钟」立刻到点、或按了「停」把轮收掉：
        // 已收 / 已到点就不要再 Finish 一次（否则同一句收尾会写两遍、通知弹两次）。
        if (_cancelled || IsFinished)
        {
            return;
        }

        if (stillDoing)
        {
            Finish();
        }
        else
        {
            Cancel();
        }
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

        if (_cancelled)
        {
            return;
        }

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

        // 【2026-12-23 接回】通知正文 = 这句 AI 写的收尾话（拿不到才是本地兜底句），
        // 标题固定「10 分钟到了」（一轮固定 10 分钟，见 FocusSessionService.DefaultMinutes）；
        // 用新 kind FocusDone：按钮是「打开 / 知道了」，不用干预那套「知道了 / 今天别再提」。
        // PromptText 必须在这之前算好——通知和页面卡片说的是同一句。
        _notifier.Show(NoticeId, "10 分钟到了", PromptText, NoticeKind.FocusDone);
    }

    /// <summary>通知上点了按钮：只有「打开」有动作（去对话页读那句收尾话）；「知道了」什么都不做。</summary>
    private void OnNotifierInvoked(string appId, NoticeAction action)
    {
        if (appId != NoticeId || action != NoticeAction.Open)
        {
            return;
        }

        _ = Task.Run(OpenChatAsync);
    }

    /// <summary>
    /// 从到点通知打开对话页（AI 刚写的那句就在那儿）。
    ///
    /// 【为什么和 ProactiveNudgeService.OpenChatAsync 同一套写法】
    /// 通知常常在别的应用全屏、或程序藏进托盘时弹出来：先 Restore 窗口，
    /// 再用侧边栏的 CurrentItem 切到 ChatPage（GoToAsync 会重建页面，对话页会闪空）。
    /// 不在这里 new 任何东西：Shell / 托盘都是进程级单例，取现有的那一个。
    /// </summary>
    private async Task OpenChatAsync()
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                MauiProgram.Services.GetService<IWindowShell>()?.Restore();

                if (Shell.Current is { } shell)
                {
                    var chat = shell.Items
                        .OfType<FlyoutItem>()
                        .FirstOrDefault(x => x.Route == "ChatPage");

                    if (chat is not null)
                    {
                        shell.CurrentItem = chat;
                    }
                }
            });
        }
        catch (Exception ex)
        {
            CrashLogger.Write("从专注到点通知打开对话页", ex);
        }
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

    public void Dispose()
    {
        _cancelled = true;
        StopTimer();
        _notifier.Invoked -= OnNotifierInvoked;
    }
}
