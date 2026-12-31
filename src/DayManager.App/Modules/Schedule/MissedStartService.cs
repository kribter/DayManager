using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Proactive;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 「到点没动」的定时检查与通知（2026-12-14）。
///
/// 【为什么单开一个服务，而不是塞进 ProactiveNudgeService】
/// 它不走"AI 主动开口"那条链：标题/正文由系统直接说事实（几件、哪几件），
/// 不调模型、不需要后端、不写对话记录；触发也是独立的（运行框架：独立触发）。
/// 和起身提醒一样，是个纯本地、纯事实的小定时器。
///
/// 【为什么一天只弹一次】
/// 定稿：不逐条弹窗，一天一次统一处理。第一次发现有"过点没勾"的就弹一条；
/// 之后当天新冒出来的没动条目不再弹通知，但在日程页的提示带里会出现、一起处理。
///
/// 【提前豁免】
/// 不想被问的条目，右滑跳过（今天不做）或改期（挪到别天）就行——
/// 判定（MissedStart）天然把它们排除，不需要额外的"豁免"标记。
/// </summary>
public sealed class MissedStartService : IDisposable
{
    /// <summary>通知 Tag（同 Tag 的通知会替换而不是叠加）。</summary>
    public const string NoticeTag = "missed";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(40);

    private readonly ItemRepository _items;
    private readonly PolicyRepository _policy;
    private readonly DayClock _clock;
    private readonly IInterventionNotifier? _notifier;

    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    public MissedStartService(
        ItemRepository items,
        PolicyRepository policy,
        DayClock clock,
        IInterventionNotifier? notifier = null)
    {
        _items = items;
        _policy = policy;
        _clock = clock;
        _notifier = notifier;

        if (_notifier is not null)
        {
            _notifier.Invoked += OnInvoked;
        }
    }

    public void Start()
    {
        if (_disposed || _timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstDelay, CheckInterval);
    }

    public async Task CheckAsync()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await CheckCoreAsync();
        }
        catch (Exception ex)
        {
            // 定时器回调里抛出去会变成未观察异常；下一分钟还会再试。
            CrashLogger.Write("到点没动检查", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task CheckCoreAsync()
    {
        if (_notifier is null)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var today = _clock.Resolve(now);
        var (dayStart, _) = _clock.RangeOf(today);

        var items = await _items.GetDayListAsync(today, _clock.StartHour);
        var missed = MissedStart.Collect(items, now, dayStart);

        if (missed.Count == 0)
        {
            return;
        }

        // 一天只问一次：问过就不再弹（新冒出来的没动条目交给日程页的提示带）。
        var key = PolicyKeys.MissedNotifiedFor(today);
        if (await _policy.GetRawAsync(key) == "1")
        {
            return;
        }

        var shown = _notifier.Show(
            NoticeTag,
            MissedStart.NotificationTitle(missed.Count),
            MissedStart.NotificationText(missed.Select(x => x.Title).ToList()),
            NoticeKind.Missed);

        if (shown)
        {
            // 真弹出来了才记"今天问过"；没弹成功下一分钟再试。
            await _policy.SetAsync(key, "1", PolicySource.User, "到点没动：今天问过一次了");
        }
    }

    private void OnInvoked(string appId, NoticeAction action)
    {
        if (!string.Equals(appId, NoticeTag, StringComparison.Ordinal))
        {
            return;
        }

        // 「去处理」和点正文都是"带我去处理"。
        if (action is NoticeAction.Open or NoticeAction.Dismissed)
        {
            _ = Task.Run(() => OpenScheduleAsync());
        }
    }

    private async Task OpenScheduleAsync()
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                MauiProgram.Services.GetService<IWindowShell>()?.Restore();

                if (Shell.Current is { } shell)
                {
                    // 侧边栏切页用 CurrentItem（GoToAsync 会重建页面）。
                    var schedule = shell.Items
                        .OfType<FlyoutItem>()
                        .FirstOrDefault(x => x.Route == "MainPage");

                    if (schedule is not null)
                    {
                        shell.CurrentItem = schedule;
                    }
                }
            });

            // 等日程页（和它的 ViewModel）切过来、把消息订阅挂上，再叫它开处理列表。
            // 没等到也没关系：日程页上本来就有「有 N 件到点没动」的提示带。
            await Task.Delay(700);
            WeakReferenceMessenger.Default.Send(new OpenMissedMessage());
        }
        catch (Exception ex)
        {
            CrashLogger.Write("从通知打开日程页", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer?.Dispose();
        _timer = null;

        if (_notifier is not null)
        {
            _notifier.Invoked -= OnInvoked;
        }
    }
}
