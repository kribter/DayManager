using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Timer;

/// <summary>
/// 忘停保护：表一直在走、人已经不在的时候，替他把表停掉。
///
/// 【为什么这件事非做不可】
/// 忘停不是"少记了几分钟"，它会把一段根本没在做事的时间记成实际用时，
/// 而这个数是全系统里唯一"他做这件事真实要花多久"的证据：
/// AI 用它排下一次的日程，时间页用它算今天有多少时间在做事，
/// 周回顾用它说"这周比上周快了"。
/// 被污染一次，后面所有这些判断都跟着错——这个项目已经为此手工清洗过一次数据。
///
/// 【为什么规则这么笨：4 小时 + 10 分钟，没有别的条件】
/// 判断"他是不是还在做"需要看他有没有在键盘鼠标上动过——那要一套输入活动采集，
/// 而它本身就会让人反感（这是记录软件最容易被卸载的那类功能）。
/// 而"单段连续 4 小时"这件事本身在概率上就几乎一定不是真的：
/// 真做事的人会中途被打断、会暂停、会点一下别的。
/// 所以这里不猜，只问一句；问不到就按最保守的方式收尾。
///
/// 【为什么自动停的时刻是"4 小时那一刻"，不是"现在"】
/// 问他的这 10 分钟里他是没有回应的——那段时间同样没有证据说明他在做事。
/// 停在 4 小时那一刻，账上多记的最多是一段本来就该被质疑的时间，不会再多 10 分钟。
///
/// 【为什么回答"还在做"就重新计 4 小时】
/// 那说明他确实在，只是没看通知。重新计是为了不让他每 10 分钟被问一次——
/// 一个会反复出现的提示，最后一定会被整个关掉。
/// </summary>
public sealed class RunawayTimerGuard : IDisposable
{
    /// <summary>
    /// 通知 Tag 前缀。点击回调要靠它认出"这是忘停那一条"，
    /// 后面的部分是该条日程的 id。
    /// </summary>
    public const string NoticePrefix = "runaway.";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>启动后稍等再第一次检查：别和开机那一串初始化抢。</summary>
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(40);

    private readonly ItemRepository _items;
    private readonly UsageRepository _usage;
    private readonly IInterventionNotifier? _notifier;

    /// <summary>托盘提示 / 窗口标题的出口。可空：没有托盘的平台上就是没有这一块。</summary>
    private readonly IWindowShell? _shell;

    /// <summary>
    /// 「先做 10 分钟」的轮：替用户停表时顺手把该条还挂着的轮收掉
    /// （否则倒计时/「到点了」卡还会对着一条已经停掉的任务说话）。
    /// 可空只是防御；它不依赖本类，构造上没有环（FocusSessionService → 仓储/通知/草稿，不看 guard）。
    /// </summary>
    private readonly FocusSessionService? _focus;

    /// <summary>每条正在计时的日程各自的进度。只存在内存里。</summary>
    /// <remarks>
    /// 【为什么"问过没有"不落库】
    /// 程序重启后重新数一遍就是了：那时距上次问已经过了多久，状态不会错到需要持久化。
    /// 落库反而要再多一个字段和一次迁移，换来的只是"少问一次"。
    /// </remarks>
    private readonly Dictionary<Guid, Watch> _watches = new();

    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    public RunawayTimerGuard(
        ItemRepository items,
        UsageRepository usage,
        IInterventionNotifier? notifier = null,
        IWindowShell? shell = null,
        FocusSessionService? focus = null)
    {
        _items = items;
        _usage = usage;
        _notifier = notifier;
        _shell = shell;
        _focus = focus;

        if (_notifier is not null)
        {
            _notifier.Invoked += OnNotifierInvoked;
        }
    }

    /// <summary>开始定时检查。重复调用安全。</summary>
    public void Start()
    {
        if (_disposed || _timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstDelay, CheckInterval);
    }

    /// <summary>
    /// 检查一次。测试可以直接调它，不用等定时器。
    /// </summary>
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
            // 定时器回调里抛出去会变成未观察异常：轻则污染崩溃日志，重则静默死掉。
            // 而"这一分钟没检查成"本身完全不需要用户知道。
            CrashLogger.Write("忘停保护检查", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task CheckCoreAsync()
    {
        var now = DateTimeOffset.Now;
        var running = await _items.GetRunningAsync();

        // 把"现在正在做什么"送到托盘和窗口标题上。
        // 这是"计时中的任务要明显"唯一真正生效的位置：忘停的人不在日程页。
        UpdateStatusHint(running, now);

        // 已经不在走表的条目，把它的记录扔掉：下次再启动是一个新的 4 小时。
        var live = running.Select(x => x.Id).ToHashSet();
        foreach (var stale in _watches.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _watches.Remove(stale);
        }

        // 他最后一次确实在电脑前的时刻。这是"人是不是已经走了"的独立证据，
        // 和"有没有回通知"是两件事——专注时不看通知很正常。
        var lastActivity = running.Count == 0
            ? null
            : await _usage.GetLastActivityAtAsync();

        foreach (var item in running)
        {
            // RunningSince 是这一段的起点；它变了说明他暂停过又重新启动了，
            // 上一条记录（包括"已经问过了"）就不作数了。
            if (!_watches.TryGetValue(item.Id, out var watch) || watch.SegmentStart != item.RunningSince)
            {
                watch = new Watch { SegmentStart = item.RunningSince!.Value, Checkpoint = item.RunningSince.Value };
                _watches[item.Id] = watch;
            }

            // 判断本身在 Core（RunawayDecider）：那是这个功能里唯一按小时算的逻辑，
            // 放在这里就只能靠真机挂四小时验一次。这里只负责"照做"和"记事"。
            var ctx = new RunawayContext
            {
                Now = now,
                SegmentStart = watch.SegmentStart,
                Checkpoint = watch.Checkpoint,
                AskedAt = watch.AskedAt,
                LastActivityAt = lastActivity
            };

            switch (RunawayDecider.Decide(ctx))
            {
                case RunawayAction.AutoStop:
                    await _items.AutoPauseAsync(item.Id, RunawayDecider.AutoStopAt(ctx));
                    _watches.Remove(item.Id);

                    _notifier?.Clear(NoticePrefix + item.Id);
                    CancelFocus(item.Id);

                    // 界面上那一行得立刻变：卡片还写着"进行中"的话，
                    // 他会以为自己没停，接着在那儿放着。
                    NotifyItemsChanged();
                    break;

                case RunawayAction.Reset:
                    // 没回通知，但人还在电脑前——他可能只是没抬头。
                    // 这种时候替他停表是错的（那会丢掉真实的记录），
                    // 所以重新计 4 小时，不打扰他。
                    watch.AskedAt = null;
                    watch.Checkpoint = now;
                    break;

                case RunawayAction.Ask:
                    watch.AskedAt = now;

                    var shown = _notifier?.Show(
                        NoticePrefix + item.Id,
                        "还在做吗？",
                        $"「{item.Title}」已经连续计时 {RunawayDecider.RunawayHours} 小时了。"
                        + $" {RunawayDecider.Grace.TotalMinutes:0} 分钟内没回应、"
                        + $"而且{RunawayDecider.AwayThreshold.TotalMinutes:0} 分钟没有设备活动，"
                        + $"我就把它停在 {RunawayDecider.RunawayHours} 小时那一刻。",
                        NoticeKind.RunawayTimer) ?? false;

                    // 通知发不出去（系统通知被关了、平台不支持）就别等他回答了，
                    // 否则这条表会一直走到天荒地老——那正是这个功能要防的事。
                    if (!shown)
                    {
                        await _items.AutoPauseAsync(item.Id, RunawayDecider.AutoStopAt(ctx));
                        _watches.Remove(item.Id);
                        CancelFocus(item.Id);
                        NotifyItemsChanged();
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// 把"现在在做什么"送到托盘提示和窗口标题上。
    ///
    /// 【为什么不放在日程页里】
    /// 忘停的现场是"人已经去做别的事了"，那时没人看日程页。
    /// 窗口标题会出现在任务栏按钮上（切窗口必经），托盘提示是鼠标停上去就能看见的一句话。
    /// </summary>
    private void UpdateStatusHint(IReadOnlyList<Item> running, DateTimeOffset now)
    {
        if (_shell is null)
        {
            return;
        }

        if (running.Count == 0)
        {
            _shell.SetStatusHint(null);
            return;
        }

        if (running.Count > 1)
        {
            _shell.SetStatusHint($"DayManager · 正在计时 {running.Count} 件事");
            return;
        }

        var only = running[0];
        var elapsed = only.RunningSince is { } since ? now - since : TimeSpan.Zero;

        // 超过一小时用 h:mm，一小时以内用 m 分钟——一眼能读懂，不用换算。
        var text = elapsed >= TimeSpan.FromHours(1)
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}"
            : $"{(int)elapsed.TotalMinutes} 分钟";

        _shell.SetStatusHint($"DayManager · 计时中：{only.Title}（{text}）");
    }

    /// <summary>他点了通知上的按钮。</summary>
    private void OnNotifierInvoked(string appId, NoticeAction action)
    {
        if (!appId.StartsWith(NoticePrefix, StringComparison.Ordinal)
            || !Guid.TryParse(appId[NoticePrefix.Length..], out var itemId))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var now = DateTimeOffset.Now;

                switch (action)
                {
                    case NoticeAction.KeepGoing:
                        // 他在：把 4 小时的刻度挪到"现在"，10 分钟的回答期限也一起清掉。
                        if (_watches.TryGetValue(itemId, out var watch))
                        {
                            watch.Checkpoint = now;
                            watch.AskedAt = null;
                        }

                        break;

                    case NoticeAction.Stopped:
                        await _items.AutoPauseAsync(itemId, now);
                        _watches.Remove(itemId);
                        CancelFocus(itemId);
                        NotifyItemsChanged();
                        break;

                    // 「知道了」之类对这个场合没有语义：既不算他在，也不算他停。
                    // 什么都不做，10 分钟后照样替他停——那才是最保守的选择。
                }
            }
            catch (Exception ex)
            {
                CrashLogger.Write("处理忘停通知点击", ex);
            }
        });
    }

    private static void NotifyItemsChanged()
    {
        // 集合和绑定属性的变更只能在 UI 线程上做：
        // 从定时器/线程池线程直接改，异常会被静默吞掉，表现是"界面一动不动"。
        MainThread.BeginInvokeOnMainThread(
            () => WeakReferenceMessenger.Default.Send(new ItemsChangedMessage()));
    }

    /// <summary>
    /// 收掉某条的 10 分钟轮。本类的调用点都在定时器回调 / Task.Run 的线程池线程上，
    /// 而会话集合绑定在界面、倒计时用的是 Dispatcher 计时器——必须回主线程做。
    /// </summary>
    private void CancelFocus(Guid itemId)
    {
        if (_focus is null)
        {
            return;
        }

        MainThread.BeginInvokeOnMainThread(() => _focus.CancelForItem(itemId));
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
            _notifier.Invoked -= OnNotifierInvoked;
        }
    }

    /// <summary>一条正在走表的日程的进度。</summary>
    private sealed class Watch
    {
        /// <summary>这一段的起点（照抄 RunningSince），用来识别"他重新按了启动"。</summary>
        public required DateTimeOffset SegmentStart { get; init; }

        /// <summary>这一轮 4 小时从哪个时刻算起。</summary>
        public DateTimeOffset Checkpoint { get; set; }

        /// <summary>什么时候问过他。为空表示这一轮还没问。</summary>
        public DateTimeOffset? AskedAt { get; set; }
    }
}
