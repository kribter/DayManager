using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using Microsoft.Extensions.DependencyInjection;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Goals;
using DayManager.App.Modules.Proactive;
using DayManager.App.Modules.Timer;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 到点提醒：只保留「有时间的条目，日程前 10 分钟」这一支（2026-12-19「朋友核心第一刀」）。
///
/// 【为什么单开一个服务，而不是继续用 ProactiveNudgeService】
/// 主动开口（早晨 / 晚间 / 周回顾 / 低完成率 / 委托 / 娱乐 / 起身 / 到点没动）已全部收起；
/// 这一支是唯一保留的主动通知，而且完全是本地规则：
///   - 不读 proactive.enabled / snoozed / 冷却；
///   - 不调 AI（不碰 ApiClient / BackendGuard / ProactiveDraftService）；
///   - 不写 ChatRepository；
///   - 只依赖清单、策略键、日界和系统通知。
/// 和主动开口彻底分开，以后接回主动开口时也不会互相牵连。
///
/// 【提醒规则（短、固定、不劝）】
///   1) 某条 Pending 且 StartAt != null：还没提醒过，且 0 &lt; StartAt - now &lt;= 10 分钟
///      → 标题「HH:mm 标题」，正文「还有 N 分钟开始」（N 向上取整，至少 1）；
///   2) 通知上按了「推后 10 分钟」：写 delay 键 = now + 10 分钟；到点（delayAt &lt;= now）
///      → 正文「推后到点了」（不再要求它还在 10 分钟窗口内）；有 delay 未到点时不按普通窗口提前响；
///   3) 补偿窗口（2026-12-20）：before != "1"、无 delay，已经到点（startAt &lt;= now）
///      且 now - startAt &lt;= 5 分钟 → 正文「到点了」；超过 5 分钟不补。
///      以前一轮只发一条就 break，后面到点的条目下一 tick 已经 remain &lt;= 0 被永久漏掉。
/// 判定与文案在 Core/Planning/BeforeReminderRules.cs（纯函数，冒烟直接测边界）；
/// 这里只负责读键、发通知、写回。同一轮里**所有**满足条件的条目都发，不再发一条就停。
/// 对象豁免：生效中的「别催 X」规矩命中标题的条目整条跳过（不提醒、不写 before；delay 项也跳过）。
/// 触发后：before 键置 "1"、delay 键清空（和原 MarkAttempted 行为一致）。
///
/// 【按钮】
///   - 开始：EnsureCountingAsync(id)——开始计时（2026-12-23 接回）：Pending → InProgress + 开表；
///           暂停中 → 继续；已在计时原样不动；也不复活已做完 / 已放弃 / 已跳过的条目；
///           写 before="1"，发 ItemsChangedMessage 刷新界面。
///   - 推后 10 分钟：清 before，写 delay = now + 10 分钟（yyyy-MM-dd HH:mm，本地时间）。
///   - 点正文（Dismissed）：恢复窗口 → 切到日程页 → 打开那条的编辑弹窗（同原 OpenItemAsync）。
///
/// 【键沿用现有格式】
///   before：PolicyKeys.ProactiveBeforePrefix + id.ToString("N")，值 "1"；
///   delay ：PolicyKeys.ProactiveBeforePrefix + "delay." + id.ToString("N")，值 "yyyy-MM-dd HH:mm"。
/// 这样以前已经提醒过 / 推后过的记录继续有效，旧数据不丢。
/// </summary>
public sealed class BeforeReminderService : IDisposable
{
    /// <summary>检查间隔：一分钟一次。</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(60);

    /// <summary>启动后先等一会儿再检查（和原主动开口同一个节奏，避开启动那一阵）。</summary>
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(25);

    /// <summary>通知 Tag 前缀：和原 ProactiveNudgeService 的 "ai.before:" 保持一致。</summary>
    private const string TagPrefix = "ai.before:";

    private const string DelayKeyPrefix = "delay.";

    private readonly ItemRepository _items;
    private readonly PolicyRepository _policy;
    private readonly DayClock _clock;
    private readonly IInterventionNotifier? _notifier;
    private readonly RuleRepository? _rules;

    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    public BeforeReminderService(
        ItemRepository items,
        PolicyRepository policy,
        DayClock clock,
        IInterventionNotifier? notifier = null,
        RuleRepository? rules = null)
    {
        _items = items;
        _policy = policy;
        _clock = clock;
        _notifier = notifier;
        _rules = rules;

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

        // 通知通道以前是 InterventionService.Start() 里注册的；它不再启动之后，
        // 这里负责把通知通道注册上（WindowsNotifier.Initialize 是幂等的）。
        try
        {
            _notifier?.Initialize();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("到点提醒初始化通知失败", ex);
        }

        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstDelay, CheckInterval);
    }

    /// <summary>检查一次（公开是为了方便测试 / 手动触发；定时器也走这里）。</summary>
    public async Task CheckAsync()
    {
        // 同一时刻只跑一个检查，避免 60 秒一拍叠上去。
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
            // Timer 回调里抛异常会冒到线程池；这里必须接住，下一分钟还会再试。
            CrashLogger.Write("到点提醒检查", ex);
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

        // 【2026-12-22 复审 N-2】跨日界的「前 10 分钟」窗口要连明天那份清单一起看。
        // 日界 4 点、now=03:55 时，_clock.Resolve(now) 是昨天，昨天清单的范围只到「今天 04:00」；
        // 04:05 开始的条目归「今天」清单，上一句只查昨天就会永远漏掉它的「还有 10 分钟开始」。
        // 日界 0 点时 23:55 查 00:05 的条目同理。这里把今天 + 明天两份清单合起来（按 Id 去重），
        // 后面的状态 / 豁免 / 提醒判定完全不变。
        var items = await _items.GetDayListAsync(today, _clock.StartHour);
        var nextDayItems = await _items.GetDayListAsync(today.AddDays(1), _clock.StartHour);
        if (nextDayItems.Count > 0)
        {
            var seen = new HashSet<Guid>(items.Select(x => x.Id));
            items = items.Concat(nextDayItems.Where(x => seen.Add(x.Id))).ToList();
        }

        // 【对象豁免在判定之前滤】旧 ProactiveNudgeService 也是在进 upcoming 前跳过；
        // 「别催 X」命中标题的整条不提醒、不写 before——包括设了 delay 的条目。
        // _rules 为 null 时（测试 / 旧构造）不做豁免，其余逻辑不变。
        List<UserRule> activeRules = _rules is null ? [] : await _rules.GetActiveAsync();

        // 按开始时间从早到晚：同一轮有多条同时到点时，先提醒最早开始的那条。
        // 不再「一轮只发一条」：推后项不能挤掉普通项，两条同时进窗口也都要响。
        foreach (var item in items.OrderBy(x => x.StartAt))
        {
            // 只看「待办 + 有开始时间」的条目：已开始 / 已完成 / 已跳过 / 放弃的都不提醒。
            if (item.Status != ItemStatus.Pending || item.StartAt is not { } startAt)
            {
                continue;
            }

            if (RuleFilter.IsObjectExempt(activeRules, item.Title))
            {
                continue;
            }

            var delayAt = await ReadDelayAtAsync(item.Id);
            var alreadyBefore = await _policy.GetRawAsync(BeforeKey(item.Id)) == "1";

            // 要不要提醒、发哪一句，全在纯函数里：delay 优先 → 已提醒过不重复 →
            // 前 10 分钟 → 到点后 5 分钟补偿 → 其余不提醒。
            var decision = BeforeReminderRules.Decide(item.Status, startAt, now, alreadyBefore, delayAt);
            var body = BeforeReminderRules.BodyFor(decision);
            if (body is null)
            {
                continue;
            }

            await NotifyAsync(item, startAt.ToLocalTime(), body);
        }
    }

    /// <summary>
    /// 发一条到点提醒，并记下「已提醒」。
    ///
    /// 【为什么发完就置 before=1 / 清 delay，不管通知有没有真的弹出来】
    /// 和原 MarkAttempted 同一个口径：通知通道被系统关掉时，如果一直不记，
    /// 它会每分钟重试、每组都写一遍库；宁可这一次没弹出来，也不要空转。
    /// 下一分钟不会重复打扰同一条。
    /// </summary>
    private async Task NotifyAsync(Item item, DateTimeOffset startLocal, string body)
    {
        var tag = TagPrefix + item.Id.ToString("N");
        var title = $"{startLocal.ToString("HH:mm", CultureInfo.InvariantCulture)} {item.Title}";

        _notifier?.Show(tag, title, body, NoticeKind.UpcomingTask);

        var beforeKey = BeforeKey(item.Id);
        await _policy.SetAsync(beforeKey, "1", PolicySource.User);
        await _policy.SetAsync(DelayKey(item.Id), "", PolicySource.User);
    }

    // ==================== 通知按钮 ====================

    private void OnNotifierInvoked(string appId, NoticeAction action)
    {
        if (!appId.StartsWith(TagPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var rawId = appId[TagPrefix.Length..];
        if (!Guid.TryParseExact(rawId, "N", out var itemId))
        {
            return;
        }

        if (action == NoticeAction.Dismissed)
        {
            // 点正文：恢复窗口、切到日程页、打开那条的编辑弹窗。
            _ = Task.Run(() => OpenItemAsync(itemId));
            return;
        }

        if (action is NoticeAction.Start or NoticeAction.Delay)
        {
            _ = Task.Run(() => HandleBeforeNoticeAsync(itemId, action));
        }
    }

    /// <summary>通知上按了「开始」或「推后 10 分钟」。</summary>
    private async Task HandleBeforeNoticeAsync(Guid itemId, NoticeAction action)
    {
        try
        {
            switch (action)
            {
                case NoticeAction.Start:
                {
                    // 【2026-12-23 接回计时】「开始」= 开始计时（旧语义）：统一走 EnsureCounting。
                    // 待办 → 进行中 + 开表；暂停中 → 继续；已在计时原样不动（不重复开段）；
                    // Done / Abandoned / Skipped 返回 null，旧通知不能把条目复活。
                    try
                    {
                        await _items.EnsureCountingAsync(itemId);
                    }
                    catch (Exception ex)
                    {
                        CrashLogger.Write("到点提醒：开始计时", ex);
                    }

                    await _policy.SetAsync(BeforeKey(itemId), "1", PolicySource.User);

                    // 【2026-12-22 复审 P1-C2】这里在 Task.Run 的线程池线程上。
                    // 订阅者（MainViewModel / GoalsViewModel）收到后会直接 Clear / Add 绑定的 ObservableCollection，
                    // 必须在主线程发，否则跨线程改集合可能抛异常或静默不刷新。
                    MainThread.BeginInvokeOnMainThread(
                        () => WeakReferenceMessenger.Default.Send(new ItemsChangedMessage()));
                    break;
                }

                case NoticeAction.Delay:
                {
                    // 清掉「已经提醒过」，把再提醒时刻记下来（本地时间，到分钟）。
                    // 下一轮检查看到 delayAt <= now 时会用「推后到点了」再提一次。
                    var dueAt = DateTimeOffset.Now.AddMinutes(10);
                    await _policy.SetAsync(BeforeKey(itemId), "", PolicySource.User);
                    await _policy.SetAsync(
                        DelayKey(itemId),
                        dueAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        PolicySource.User);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("处理到点提醒的按钮", ex);
        }
    }

    /// <summary>
    /// 点通知正文：把窗口叫回来、切到日程页，并直接开出那条的编辑弹窗。
    /// 逻辑照抄原 ProactiveNudgeService.OpenItemAsync（只保留这一支需要的依赖）。
    /// </summary>
    private async Task OpenItemAsync(Guid itemId)
    {
        try
        {
            // 【2026-12-22 复审 P2-5g】以前只查「今天清单」再按 id 找：
            // 条目被跳过 / 改期到别天后就找不到，点通知正文静默无反应。
            // 这里直接按 id 取（软删过滤器会挡住被删的），改到哪天都能打开编辑。
            var item = await _items.GetByIdAsync(itemId);
            if (item is null)
            {
                return;
            }

            await MainThread.InvokeOnMainThreadAsync(async () =>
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

                    var store = MauiProgram.Services.GetService<IItemStore>();
                    if (store is not null)
                    {
                        await shell.Navigation.PushModalAsync(new ItemEditPage(item, store, () => { }));
                    }
                }
            });
        }
        catch (Exception ex)
        {
            CrashLogger.Write("从到点提醒打开那条任务", ex);
        }
    }

    // ==================== 键与格式 ====================

    private static string BeforeKey(Guid itemId) =>
        PolicyKeys.ProactiveBeforePrefix + itemId.ToString("N");

    private static string DelayKey(Guid itemId) =>
        PolicyKeys.ProactiveBeforePrefix + DelayKeyPrefix + itemId.ToString("N");

    private async Task<DateTimeOffset?> ReadDelayAtAsync(Guid itemId)
    {
        var raw = await _policy.GetRawAsync(DelayKey(itemId));

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : null;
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
}
