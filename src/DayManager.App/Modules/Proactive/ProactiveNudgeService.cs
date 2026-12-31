using System.Globalization;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Chat;
using DayManager.App.Modules.Schedule;
using DayManager.App.Modules.Settings;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Proactive;

/// <summary>
/// AI 主动开口：定时看一眼"该不该说话"，该说就让后端生成一句，然后弹通知 + 写进对话。
///
/// 【为什么触发判断放在客户端，而不是后端起个定时任务】
/// 两条硬理由：
///   1. **通知能力只在客户端**。后端是个控制台进程，弹不出 toast；
///      就算它能弹，客户端关着的时候弹给谁看。
///   2. **后端不知道客户端还活着没有**。客户端退出了后端还在跑（实测过的），
///      那时它自说自话，没人收得到。
/// 所以客户端负责"什么时候说"，后端只负责"说什么"。
///
/// 【为什么要写进对话记录，光弹通知不行吗】
/// 通知会滑走。滑走之后这句话就彻底消失了——
/// 用户没法回它、没法撤它，甚至记不清它说过什么。
/// 写进对话，它就成了这段关系里真实发生过的一句：
/// 打开对话页看得见，能接着往下聊。
/// </summary>
public sealed class ProactiveNudgeService : IDisposable
{
    /// <summary>检查间隔。和干预引擎同一个节奏：一分钟一次。</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(60);

    /// <summary>启动后先等一会儿再检查：刚开机那阵子后端还在预热，别抢。</summary>
    private static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(25);

    /// <summary>
    /// 通知用这个前缀打 Tag。
    ///
    /// 【为什么要能被认出来】用户点「今天别再提了」时，回调带回的是这个字符串，
    /// 得靠它区分"这是 AI 说的话"和"这是某个娱乐应用被拦了"。
    /// </summary>
    public const string NoticePrefix = "ai.";

    private readonly ItemRepository _items;
    private readonly ChatRepository _chat;
    private readonly PromiseRepository _promises;
    private readonly UsageRepository _usage;
    private readonly RuleRepository _rules;
    private readonly PolicyRepository _policy;
    private readonly ApiClient _api;
    private readonly BackendGuard _guard;
    private readonly AiSettings _ai;
    private readonly IInterventionNotifier? _notifier;

    /// <summary>「今天从几点算起」的唯一出处（2026-12-05 统一日界）。</summary>
    private readonly DayClock _clock;

    private System.Threading.Timer? _timer;
    private int _running;

    /// <summary>上一次做"委托过期结算"是哪一天（按凌晨 5 点日界）。每天只做一次。</summary>
    private DateOnly? _expiredForDay;
    private bool _disposed;

    /// <summary>最近一次开口的结果。显示在时间页上（这个功能平时是静默的，得有个心跳）。</summary>
    public string StatusText { get; private set; } = "还没检查过";

    /// <summary>状态变了（时间页要跟着更新）。</summary>
    public event Action? StatusChanged;

    public ProactiveNudgeService(
        ItemRepository items,
        ChatRepository chat,
        PromiseRepository promises,
        UsageRepository usage,
        RuleRepository rules,
        PolicyRepository policy,
        ApiClient api,
        BackendGuard guard,
        AiSettings ai,
        DayClock clock,
        IInterventionNotifier? notifier = null)
    {
        _items = items;
        _chat = chat;
        _promises = promises;
        _usage = usage;
        _rules = rules;
        _policy = policy;
        _api = api;
        _guard = guard;
        _ai = ai;
        _clock = clock;
        _notifier = notifier;

        if (_notifier is not null)
        {
            _notifier.Invoked += OnNotifierInvoked;
        }
    }

    /// <summary>开始定时检查。重复调用是安全的。</summary>
    public void Start()
    {
        if (_disposed || _timer is not null)
        {
            return;
        }

        _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, FirstDelay, CheckInterval);
    }

    /// <summary>
    /// 检查一次。
    /// </summary>
    public async Task CheckAsync()
    {
        // 同一时刻只跑一个检查：AI 一轮要几十秒，一分钟的间隔很容易叠上去。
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
            // 【为什么这里必须接住】
            // Timer 回调里抛出的异常会一路冒到线程池，最后要么被记成"未观察异常"
            // 污染崩溃日志，要么直接让进程静默死掉。
            // 而"检查一次失败"本身完全不需要用户知道——下一分钟还会再试。
            SetStatus("检查时出错了（不影响使用，下一分钟会再试）");
            CrashLogger.Write("AI 主动开口检查", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task CheckCoreAsync()
    {
        var now = DateTimeOffset.Now;

        // 【日界问 DayClock，不再写死 5 点】用日历日的话，凌晨 1 点会被算成"新的一天"：
        // 已经开始打招呼，而那个人其实还没睡，昨晚的晚间总结也还没说。
        // 2026-12-05 起日界可调（0–6，默认 0），所有链路问同一个出口。
        var today = _clock.Resolve(now);

        var enabled = await _policy.GetBoolAsync(PolicyKeys.ProactiveEnabled, true);

        // 今天被赦免过：整整天都不再开口。
        // 走 Decider 的 Enabled 而不是单独 return，是为了让状态文字说清是哪一条挡住的。
        var snoozed = await _policy.GetRawAsync(PolicyKeys.ProactiveSnoozed);
        var isSnoozed = string.Equals(snoozed, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

        var fired = new HashSet<ProactiveKind>();
        foreach (var kind in new[] { ProactiveKind.Morning, ProactiveKind.Evening, ProactiveKind.LowRate })
        {
            var raw = await _policy.GetRawAsync(FiredKey(kind, today));
            if (raw == "1")
            {
                fired.Add(kind);
            }
        }

        // 下一次"日程前提醒"要排除已经提醒过的。
        var items = await _items.GetDayListAsync(today, _clock.StartHour);

        // 【对象豁免在开口判定之前滤】定稿：规矩要在代码里执行，不能只写在提示词里。
        // 他说过"别催开题报告"，那这一条就不该被拿来开口——手动点开口仍照做（手动优先）。
        var activeRules = await _rules.GetActiveAsync();

        var upcoming = new List<ProactiveUpcoming>();
        foreach (var it in items.Where(x => x.StartAt is not null && x.Status == ItemStatus.Pending))
        {
            if (RuleFilter.IsObjectExempt(activeRules, it.Title))
            {
                continue;
            }

            // 【「推后 10 分钟」怎么实现】
            // 不另写一套定时器：到点后把这条当成"1 分钟后开始"塞回判定，
            // 走的就是同一条日程前提醒链路（标题、按钮、开始动作都复用）。
            var delayAt = await ReadDelayAtAsync(it.Id);

            if (delayAt is { } due && due <= now)
            {
                upcoming.Add(new ProactiveUpcoming(it.Id, it.Title, it.MinimalStep, now.AddMinutes(1)));
                continue;
            }

            var already = await _policy.GetRawAsync(BeforeKey(it.Id));
            if (already == "1")
            {
                continue;
            }

            upcoming.Add(new ProactiveUpcoming(it.Id, it.Title, it.MinimalStep, it.StartAt!.Value));
        }

        // 此刻他是不是真的在用电脑：采集器最近 3 分钟还有记录才算。
        // 只用"程序在跑"判断的话，开机自启会对着空房间说早上好。
        var activeNow = await IsActiveNowAsync(now);

        // 委托：到点的要开口，过了日界的要结账。
        var dueDelegations = (await CollectDueDelegationsAsync(now))
            .Where(x => !RuleFilter.IsObjectExempt(activeRules, x.Content))
            .ToList();

        var eveningStart = await ReadEveningStartAsync();

        // 最近几天的完成情况：判断"是不是一直很低"。
        var recent = new List<ProactiveDayRatio>();
        for (var i = 3; i >= 1; i--)
        {
            var d = today.AddDays(-i);
            var s = await _items.GetDayStatsAsync(d, _clock.StartHour);
            recent.Add(new ProactiveDayRatio(d, s.Total, s.Done));
        }

        var lastAt = await ReadLastAtAsync();

        var decision = ProactiveDecider.Decide(new ProactiveContext
        {
            Now = now,
            Enabled = enabled && !isSnoozed,
            FiredToday = fired,
            LastFiredAt = lastAt,
            Upcoming = upcoming,
            DueDelegations = dueDelegations,
            ActiveNow = activeNow,
            EveningStart = eveningStart,
            DayStartHour = _clock.StartHour,
            RecentDays = recent
        });

        if (!decision.ShouldSpeak)
        {
            SetStatus(describeSkip(decision.Reason, isSnoozed));
            return;
        }

        // 委托场合要把"他让我说什么"一起送过去：后端不自己查库，
        // 免得它念的和我这边以为的对不上（只让一方决定"问哪一条"）。
        var delegationContent = decision.PromiseId is { } pid
            ? dueDelegations.FirstOrDefault(x => x.PromiseId == pid)?.Content
            : null;

        await SpeakAsync(decision, today, delegationContent: delegationContent);

        // 局部函数：把"为什么不说"写成一句人话。
        static string describeSkip(ProactiveSkipReason reason, bool snoozed) => reason switch
        {
            ProactiveSkipReason.Disabled when snoozed => "今天你说过别再提了，它闭嘴了",
            ProactiveSkipReason.Disabled => "主动开口已关闭",
            ProactiveSkipReason.CoolingDown => "刚说过，冷却中",
            _ => "这一刻没什么要说的"
        };
    }

    /// <summary>采集器最近 3 分钟还有记录，就认为他现在真的在用电脑。</summary>
    /// <remarks>
    /// 【为什么是 3 分钟】和采集器判断"人走了"的阈值一致（IdleThreshold）。
    /// 两个数不一致的话会出现"采集认为他在、打招呼判断认为他不在"这种自相矛盾。
    /// </remarks>
    private async Task<bool> IsActiveNowAsync(DateTimeOffset now)
    {
        try
        {
            var last = await _usage.GetLastActivityAtAsync();
            return last is { } at && now - at <= TimeSpan.FromMinutes(3);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("判断他是否在用电脑", ex);
            return false;
        }
    }

    /// <summary>读晚间总结的时刻（设置项，HH:mm）。读不出来就用默认 21:30。</summary>
    private async Task<TimeOnly> ReadEveningStartAsync()
    {
        try
        {
            var raw = await _policy.GetRawAsync(PolicyKeys.ProactiveEveningStart);

            if (TimeOnly.TryParseExact(raw, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
            {
                return ProactiveDecider.NormalizeEveningStart(parsed, _clock.StartHour);
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("读取晚间时间", ex);
        }

        return ProactiveDecider.DefaultEveningStart;
    }

    /// <summary>
    /// 收集"今天已到点、还没开口"的委托，顺带把过了日界的结掉。
    ///
    /// 【为什么按日界（凌晨 5 点）切，而不是按 0 点】
    /// 委托是"那一天的事"。凌晨 1 点还没开口的委托，对熬夜的人来说仍然是"今天"；
    /// 但昨天白天没说的，今天再补一句"你昨天让我问的"已经没有意义了——
    /// 所以按凌晨 5 点切：5 点前的仍算当天，5 点后作废。
    /// </summary>
    private async Task<IReadOnlyList<ProactiveDelegation>> CollectDueDelegationsAsync(DateTimeOffset now)
    {
        try
        {
            var today = _clock.Resolve(now);
            var (dayStart, _) = _clock.RangeOf(today);

            // 每天只结一次账：每分钟查一遍过期没有意义，而且会写日志。
            if (_expiredForDay != today)
            {
                _expiredForDay = today;
                await _promises.ExpireOverdueAsync(dayStart);
            }

            // 除了"时间到点"，还要看"等的那件事做完了没"（事件型委托）。
            var pending = await _promises.GetPendingAsync();

            var result = new List<ProactiveDelegation>();

            foreach (var p in pending)
            {
                if (p.DueAt is not { } dueAt)
                {
                    continue;
                }

                if (p.TriggerKind == PromiseTriggerKind.ItemDone && p.TriggerItemId is { } triggerId)
                {
                    var trigger = await _items.GetByIdAsync(triggerId);

                    // 触发的那条做完了 → 开口。
                    if (trigger?.Status == ItemStatus.Done)
                    {
                        result.Add(new ProactiveDelegation(p.Id, p.Content, dueAt));
                        continue;
                    }

                    // 悬空兜底：那条一直没做、过了它的兜底日期 → 也开口一次问"还等不等"。
                    if (dueAt < dayStart)
                    {
                        result.Add(new ProactiveDelegation(p.Id, p.Content, dueAt));
                    }

                    continue;
                }

                // 按时间的：过了日界的已经在上一步标成 Expired，这里只认今天的。
                if (dueAt >= dayStart && dueAt <= now)
                {
                    result.Add(new ProactiveDelegation(p.Id, p.Content, dueAt));
                }
            }

            return result
                .OrderBy(x => x.DueAt)
                .ToList();
        }
        catch (Exception ex)
        {
            // 委托读不出来最坏的结果是这一分钟不开口，下一分钟还会再试。
            CrashLogger.Write("读取到期委托", ex);
            return Array.Empty<ProactiveDelegation>();
        }
    }

    /// <summary>
    /// 让 AI 说一句并送出去。
    /// </summary>
    /// <param name="markAsFired">是否记下"今天说过了"。手动测试时传 false。</param>
    public async Task<string> SpeakNowAsync(ProactiveKind kind, Guid? itemId = null, bool markAsFired = true)
    {
        var today = _clock.Today;
        return await SpeakAsync(new ProactiveDecision(kind, itemId, ProactiveSkipReason.None), today, markAsFired);
    }

    private async Task<string> SpeakAsync(
        ProactiveDecision decision,
        DateOnly today,
        bool markAsFired = true,
        string? delegationContent = null)
    {
        var kind = decision.Kind;

        // 后端不在就拉起来。这一步是必要的：开机自启后如果一直没打开对话页，
        // 后端可能还没起来（虽然启动时会预热一次，但它也可能已经崩了）。
        var health = await _guard.EnsureAsync();

        if (!health.Ok)
        {
            SetStatus($"想说话但连不上 AI 服务：{health.ErrorMessage}");
            await MarkAttemptedAsync(markAsFired, false, kind, today, decision.ItemId);
            return string.Empty;
        }

        // 密钥改成界面填之后，服务端那份是刻意留空的；客户端填的那把
        // 会随下面的请求带上，同样算就绪。这里拦错一次的代价是
        // "该开口的晚上一次都没说"，所以要宽松而不是严格。
        if (!health.AiReady && !_ai.HasKey)
        {
            SetStatus("AI 服务在，但 AI 密钥还没填（设置 → AI 接入）");
            await MarkAttemptedAsync(markAsFired, false, kind, today, decision.ItemId);
            return string.Empty;
        }

        SetStatus($"正在想该怎么说（{KindName(kind)}）……");

        var reply = await _api.ProactiveAsync(
            kind.ToString().ToLowerInvariant(), decision.ItemId, today,
            delegationContent: delegationContent);

        if (!reply.Ok || string.IsNullOrWhiteSpace(reply.Text))
        {
            // 【为什么失败也要记一次冷却】
            // 不记的话，下一分钟又来一次，而模型本来就慢，
            // 于是每分钟都发起一次几十秒的请求——那是在给自己制造卡顿。
            // 记冷却但不记"说过了"：过一阵子还会再试，今天这次不算数。
            SetStatus(string.IsNullOrWhiteSpace(reply.Error)
                ? "AI 这次没说出话来，过会儿再试"
                : $"AI 没说出话来：{reply.Error}");
            await MarkAttemptedAsync(markAsFired, false, kind, today, decision.ItemId);
            return string.Empty;
        }

        // ---------- 写进对话 ----------
        //
        // 【为什么先写库再弹通知】
        // 通知是给用户看的，对话是给用户回的。万一写库失败，
        // 至少不该出现"通知弹了、打开对话页却找不到这句话"——
        // 那会让人以为自己记错了。所以先写，写失败就整轮放弃。
        try
        {
            await _chat.AddAsync(ChatMessage.RoleAssistant, reply.Text);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存 AI 主动说的话", ex);
            SetStatus("话说出来了，但没能存进对话");
            await MarkAttemptedAsync(markAsFired, false, kind, today, decision.ItemId);
            return string.Empty;
        }

        // 通知上的标题与按钮按场合分开（定稿 5.3：左边做动作、右边别管我）。
        string title;
        string tag;

        // 【为什么默认是 Proactive 而不是 Intervention】2026-12-04 的 bug：
        // 晚间总结也套了干预那套「等 5 / 10 / 30 分钟 + 今天别再提了」，
        // 但这里根本不存在"被拦的娱乐应用"，四个按钮按了全都什么都不会发生。
        // 纯消息给「打开 / 知道了」，干预那条路只在真正拦应用时走。
        var noticeKind = NoticeKind.Proactive;

        if (kind == ProactiveKind.Before && decision.ItemId is { } beforeId)
        {
            // 【标题里放信息，不放场合名】
            // 「日程前提醒」这种标题等于没说；「14:00 开组会」他一眼就知道是哪件事。
            // 时间由系统拼（和"还有 X 分钟"同一个来源），不让模型自己算。
            var item = await SafeFindItemAsync(beforeId);
            var when = item?.StartAt?.ToLocalTime().ToString("HH:mm") ?? "";
            var what = string.IsNullOrWhiteSpace(item?.Title) ? "有件事要开始了" : item!.Title;
            title = string.IsNullOrWhiteSpace(when) ? what : $"{when} {what}";

            // tag 里带上 id：点"开始"要知道是哪一条，点"推后"也要把这一条再排一次。
            tag = NoticePrefix + "before:" + beforeId.ToString("N");
            noticeKind = NoticeKind.UpcomingTask;
        }
        else
        {
            title = string.IsNullOrWhiteSpace(reply.Title) ? KindName(kind) : reply.Title;
            tag = NoticePrefix + kind.ToString().ToLowerInvariant();
        }

        _notifier?.Show(tag, title, reply.Text, noticeKind);

        // 通知对话页：跨 Tab 刷新不能依赖 OnAppearing（Shell 切 Tab 不保证触发）。
        WeakReferenceMessenger.Default.Send(new ProactiveSpokeMessage());

        SetStatus($"刚说了（{KindName(kind)}）：{TrimOneLine(reply.Text)}");

        await MarkAttemptedAsync(markAsFired, true, kind, today, decision.ItemId);

        // 【委托的结账由系统做，不依赖模型自觉】
        // 说出去就算兑现：那条委托从此不再出现在列表里、也不会再被读出来问第二遍。
        // 如果让它自己决定要不要销账，忘一次就会每天被念一遍——旧承诺账就这么坏的。
        if (kind == ProactiveKind.FollowUp && decision.PromiseId is { } promiseId)
        {
            await _promises.MarkDoneAsync(promiseId);
        }

        return reply.Text;
    }

    /// <summary>
    /// 记下这一轮的结果。
    /// </summary>
    /// <param name="markAsFired">手动测试时为 false：不写"今天说过了"，也不写冷却。</param>
    /// <param name="succeeded">是否真的说成了。</param>
    private async Task MarkAttemptedAsync(
        bool markAsFired, bool succeeded, ProactiveKind kind, DateOnly today, Guid? itemId)
    {
        if (!markAsFired)
        {
            return;
        }

        // 冷却：不管成败都记。失败也记是为了不让它每分钟重试一次（见上面的注释）。
        await _policy.SetAsync(PolicyKeys.ProactiveLastAt,
            DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            PolicySource.User);

        if (!succeeded)
        {
            return;
        }

        // 「日程前提醒」按条目记，其余按场合 + 日期记一天一次。
        if (kind == ProactiveKind.Before && itemId is { } id)
        {
            await _policy.SetAsync(BeforeKey(id), "1", PolicySource.User);

            // 延后键用完即清：不清的话下一轮又会把它当成"该开始了"，一分钟一条。
            await _policy.SetAsync(
                PolicyKeys.ProactiveBeforePrefix + "delay." + id.ToString("N"), "", PolicySource.User);
            return;
        }

        await _policy.SetAsync(FiredKey(kind, today), "1", PolicySource.User);
    }

    /// <summary>
    /// 通知上的按钮被点了。
    ///
    /// 【为什么只处理「今天别再提了」】
    /// 「知道了」是这次到此为止，不需要任何动作——通知自己会收起来。
    /// 而赦免必须落库：它是跨重启生效的承诺，用户按过就必须算数。
    /// </summary>
    private void OnNotifierInvoked(string appId, NoticeAction action)
    {
        if (!appId.StartsWith(NoticePrefix, StringComparison.Ordinal))
        {
            return;
        }

        // 日程前提醒的两个按钮：开始 / 推后 10 分钟。
        if (appId.StartsWith(NoticePrefix + "before:", StringComparison.Ordinal))
        {
            var rawId = appId[(NoticePrefix.Length + "before:".Length)..];

            if (Guid.TryParseExact(rawId, "N", out var itemId))
            {
                // 点正文（没按按钮）= "带我去看那条"。定稿：点开直达那条任务，
                // 不是只把软件打开。所以这里恢复窗口 + 切到日程页 + 直接开出那条的编辑弹窗。
                if (action == NoticeAction.Dismissed)
                {
                    _ = Task.Run(() => OpenItemAsync(itemId));
                }
                else
                {
                    _ = Task.Run(() => HandleBeforeNoticeAsync(itemId, action));
                }
            }

            return;
        }

        // 【2026-12-04】AI 主动开口的那条通知只挂「打开」和「别再提」。
        // 「打开」和"点正文"都是去读那句话：窗口叫到前面、切到对话页，话就在那儿。
        // 点正文时系统不给 action 参数（落到 Dismissed），语义同样是"带我去看"。
        if (action is NoticeAction.Open or NoticeAction.Dismissed)
        {
            _ = Task.Run(() => OpenChatAsync());
            return;
        }

        if (action != NoticeAction.Snooze)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _policy.SetAsync(PolicyKeys.ProactiveSnoozed,
                    _clock.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    PolicySource.User);
                SetStatus("今天你说过别再提了，它闭嘴了");
            }
            catch (Exception ex)
            {
                CrashLogger.Write("记录主动开口赦免", ex);
            }
        });
    }

    /// <summary>
    /// 日程前提醒上按了键。
    ///
    /// 【为什么"开始"直接开始计时，而不是只打开界面】
    /// 这一条提醒的全部意义就是"现在该动起来了"。用户已经按了开始，
    /// 再让他去清单里找到那条、再点一次开始，等于把刚跨过去的门槛重新立起来。
    /// </summary>
    private async Task HandleBeforeNoticeAsync(Guid itemId, NoticeAction action)
    {
        try
        {
            switch (action)
            {
                case NoticeAction.Start:
                {
                    var item = await _items.GetRunningAsync();

                    // 已经在走了就别再切一次（那会把它暂停）。
                    if (item.All(x => x.Id != itemId))
                    {
                        await _items.ToggleStartPauseAsync(itemId);
                    }

                    await _policy.SetAsync(BeforeKey(itemId), "1", PolicySource.User);
                    SetStatus("通知上按了「开始」，已经帮他开表了");
                    WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
                    break;
                }

                case NoticeAction.Delay:
                {
                    // 清掉"今天已经提醒过"，再把这条的再提醒时刻记下来；
                    // 下一轮检查会把它当成"即将开始"重新开口（见 CheckCoreAsync）。
                    var dueAt = DateTimeOffset.Now.AddMinutes(10);

                    await _policy.SetAsync(BeforeKey(itemId), "", PolicySource.User);
                    await _policy.SetAsync(
                        PolicyKeys.ProactiveBeforePrefix + "delay." + itemId.ToString("N"),
                        dueAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        PolicySource.User);

                    SetStatus("推后 10 分钟，到点再提一次");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("处理日程前提醒的按钮", ex);
        }
    }

    /// <summary>
    /// 点通知正文：把窗口叫回来、切到日程页，并直接开出那条的编辑弹窗。
    ///
    /// 【为什么连窗口一起叫回来】通知常常在别的应用全屏时弹出（甚至程序藏在托盘里）。
    /// 只切内部 Tab 的话，用户点完看到的还是原来那个窗口——等于没反应。
    /// </summary>
    /// <summary>
    /// 从通知打开对话页（AI 刚刚说的那段话就存在那儿）。
    ///
    /// 【为什么不让用户自己去找】通知只在屏幕上停一会儿，
    /// 点开的全部意义就是"我这就去读它"；再让他从侧边栏翻一遍等于把这条通知作废。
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
                    // 侧边栏切页用 CurrentItem（GoToAsync 会重建页面，对话页因此闪空过）。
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
            CrashLogger.Write("从通知打开对话页", ex);
        }
    }

    private async Task OpenItemAsync(Guid itemId)
    {
        try
        {
            var item = await SafeFindItemAsync(itemId);

            if (item is null)
            {
                return;
            }

            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                MauiProgram.Services.GetService<IWindowShell>()?.Restore();

                if (Shell.Current is { } shell)
                {
                    // 侧边栏切页用 CurrentItem（GoToAsync 会重建页面，对话页因此闪空过）。
                    var schedule = shell.Items
                        .OfType<FlyoutItem>()
                        .FirstOrDefault(x => x.Route == "MainPage");

                    if (schedule is not null)
                    {
                        shell.CurrentItem = schedule;
                    }

                    var store = MauiProgram.Services.GetService<DayManager.App.Modules.Schedule.IItemStore>();

                    if (store is not null)
                    {
                        await shell.Navigation.PushModalAsync(new ItemEditPage(item, store, () => { }));
                    }
                }
            });
        }
        catch (Exception ex)
        {
            CrashLogger.Write("从通知打开那条任务", ex);
        }
    }

    /// <summary>按 id 取今天的清单里的那一条（拿不到就返回 null，标题退回一句话）。</summary>
    private async Task<Item?> SafeFindItemAsync(Guid itemId)
    {
        try
        {
            var items = await _items.GetDayListAsync(_clock.Today, _clock.StartHour);
            return items.FirstOrDefault(x => x.Id == itemId);
        }
        catch (Exception ex)
        {
            CrashLogger.Write("取通知里那条日程", ex);
            return null;
        }
    }

    /// <summary>读这条被推后到的时刻。没有就返回 null。</summary>
    private async Task<DateTimeOffset?> ReadDelayAtAsync(Guid itemId)
    {
        var raw = await _policy.GetRawAsync(
            PolicyKeys.ProactiveBeforePrefix + "delay." + itemId.ToString("N"));

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : null;
    }

    private async Task<DateTimeOffset?> ReadLastAtAsync()
    {
        var raw = await _policy.GetRawAsync(PolicyKeys.ProactiveLastAt);

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed
            : null;
    }

    private static string FiredKey(ProactiveKind kind, DateOnly day) =>
        PolicyKeys.ProactiveFiredPrefix + kind.ToString().ToLowerInvariant() + "." +
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string BeforeKey(Guid itemId) =>
        PolicyKeys.ProactiveBeforePrefix + itemId.ToString("N");

    private void SetStatus(string text)
    {
        StatusText = text;
        StatusChanged?.Invoke();
    }

    private static string TrimOneLine(string text)
    {
        var one = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return one.Length > 40 ? one[..40] + "…" : one;
    }

    /// <summary>场合的中文名，用于通知标题和界面。</summary>
    public static string KindName(ProactiveKind kind) => kind switch
    {
        ProactiveKind.Morning => "早晨计划",
        ProactiveKind.Before => "日程前提醒",
        ProactiveKind.Evening => "晚间总结",
        ProactiveKind.LowRate => "最近有点卡",
        ProactiveKind.FollowUp => "你让我问的事",
        // 娱乐干预目前不走这个服务（它有自己的通知通道），
        // 但名字先写死在这：万一以后合并，标题不会退化成"主动开口"。
        ProactiveKind.Nudge => "娱乐干预",
        _ => "主动开口"
    };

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
