
using DayManager.Core.Common;

namespace DayManager.Core.Modules.Proactive;

/// <summary>
/// AI 主动开口的六种场合。
///
/// 【为什么要区分场合，而不是统一成"AI 想说话了"】
/// 这六种话的**内容骨架完全不同**：早晨要告诉他今天有什么、建议先动哪一件；
/// 晚间只给一句 60-80 字的总结；日程前提醒必须点名那一条；
/// 连续低完成率那次要换语气；干预那句是人在刷视频时抢进来的，
/// 比别的都短；而专注到点那句是收尾的正反馈，先承认做了再说下一步。
/// 混成一种，模型只能靠猜语气，结果就是每次都说一堆正确的废话。
///
/// 【为什么干预放在这里，而不是让客户端自己写一句】
/// 客户端决定"该不该提醒"（它在现场、知道要不要打扰），
/// 这里决定"说什么"（AI 看得懂"12点前躺下"是半夜的事，本地模板看不懂）。
/// 分工和其余几种场合完全一样，没有理由给它开个例外。
/// </summary>
public enum ProactiveKind
{
    /// <summary>没什么可说的。</summary>
    None = 0,

    /// <summary>早晨计划：今天排了什么、先动哪一件。</summary>
    Morning = 1,

    /// <summary>日程前提醒：某一条马上要开始了。</summary>
    Before = 2,

    /// <summary>晚间总结：正反馈 + 一个具体建议 + 一个数据。</summary>
    Evening = 3,

    /// <summary>连续几天完成率很低时的严肃谈话。</summary>
    LowRate = 4,

    /// <summary>娱乐超时干预：他在刷，要抢一句话让他动起来。</summary>
    Nudge = 5,

    /// <summary>
    /// 委托到点：他让你「到点问我」的那件事，时间到了。
    ///
    /// 【为什么单独一种，而不是并在日程前提醒里】
    /// 话的来源不同：日程前提醒说的是"你排的事要开始了"，
    /// 这条说的是"你让我问你的那件事"。混在一起，模型会把它说成催促，
    /// 而委托的全部意思是"我记着你说过的话"。
    /// </summary>
    FollowUp = 7,

    /// <summary>
    /// 专注到点：一轮「先做 10 分钟」跑完时的收尾。
    ///
    /// 【为什么它要单独算一种场合，而不是沿用 nudge】
    /// 两句话的处境是反的：干预是他**在做别的事**时抢进来，语气要短、要催；
    /// 专注到点是他**刚做完**的时候，第一句必须是"你已经动了"，
    /// 而不是"接下来还差什么"。混用会让正 feedback 变成考核。
    /// </summary>
    Focus = 6
}

/// <summary>
/// 为什么没开口。**和干预引擎一样，"不说"必须能说清是哪一条挡住的**——
/// 四种场合在界面上的表现完全一样（什么都没有），不写清楚就只能靠猜。
/// </summary>
public enum ProactiveSkipReason
{
    /// <summary>该开口。</summary>
    None = 0,

    /// <summary>总开关关着。</summary>
    Disabled = 1,

    /// <summary>距上次开口还在冷却时间里。</summary>
    CoolingDown = 2,

    /// <summary>该说的都说过了，或者还没到点儿。</summary>
    NothingToSay = 3
}

/// <summary>一条马上要开始的日程。</summary>
public sealed record ProactiveUpcoming(
    Guid ItemId,
    string Title,
    string? MinimalStep,
    DateTimeOffset StartAt);

/// <summary>一条到点的委托。</summary>
public sealed record ProactiveDelegation(Guid PromiseId, string Content, DateTimeOffset DueAt);

/// <summary>
/// 某一天的完成情况。
///
/// 【为什么同时要 Total 和 Done，而不是直接传一个比率】
/// 空一天（一件都没排）不该被算成"完成率 0%"。
/// 那是休息，不是失败。判断需要看得见分母，光有比率没法区分这两种情况。
/// </summary>
public sealed record ProactiveDayRatio(DateOnly Day, int Total, int Done);

/// <summary>判定的全部输入。做成对象是为了不让调用方在参数顺序上出错。</summary>
public sealed record ProactiveContext
{
    /// <summary>现在。</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>总开关。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>今天已经开过口的场合。同一种一天只说一次。</summary>
    public IReadOnlySet<ProactiveKind> FiredToday { get; init; } = new HashSet<ProactiveKind>();

    /// <summary>上一次开口的时刻。用来做冷却，避免几种话挤在一起说。</summary>
    public DateTimeOffset? LastFiredAt { get; init; }

    /// <summary>
    /// 他现在是不是真的在用电脑（采集器最近几分钟还有记录）。
    ///
    /// 【为什么必须这个条件】开机自启时程序先起来了、人还没坐过来。
    /// 那时说"早上好，今天你有三件事"是说给空房间听的——等他回来，
    /// 那句话既过期又尴尬。只有"看见他"才打招呼。
    /// </summary>
    public bool ActiveNow { get; init; }

    /// <summary>
    /// 晚间总结的时刻（默认 21:30，设置里可改，上限是「日界那一刻」）。
    ///
    /// 【为什么上限跟着日界走（2026-12-05）】日界 0 点时只能设到 23:59；
    /// 设 4 点可以到 03:59。否则 00:30 的"晚间总结"在 0 点边界下会被算进新的一天，
    /// 那一条永远说不出去了。
    /// </summary>
    public TimeOnly EveningStart { get; init; } = ProactiveDecider.DefaultEveningStart;

    /// <summary>
    /// 判定用的日界（0–6 点，默认 0）。
    ///
    /// 【为什么放进来而不是让 Decider 自己读设置】
    /// 它是纯函数：同一个时刻 + 同一个日界 → 同一个结论，冒烟才能把任意组合都跑一遍。
    /// 服务那边从 <c>DayClock</c> 拿值传进来。
    /// </summary>
    public int DayStartHour { get; init; } = DayBoundary.DefaultStartHour;

    /// <summary>还没提醒过的、即将开始的日程。</summary>
    public IReadOnlyList<ProactiveUpcoming> Upcoming { get; init; } = Array.Empty<ProactiveUpcoming>();

    /// <summary>
    /// 已经到点、还没开口的委托（他让你到点问他的事）。
    ///
    /// 【为什么按"到点"筛，而不是把全部委托都传进来】
    /// 没到点就开口等于提前打扰，而且判定层不该知道"委托"这个概念之外的任何事。
    /// </summary>
    public IReadOnlyList<ProactiveDelegation> DueDelegations { get; init; } = Array.Empty<ProactiveDelegation>();

    /// <summary>
    /// 最近几天（不含今天）的完成情况，按日期升序。
    /// 判断"连续几天很低"只需要看前面这几天——今天还没过完，算它不公平。
    /// </summary>
    public IReadOnlyList<ProactiveDayRatio> RecentDays { get; init; } = Array.Empty<ProactiveDayRatio>();
}

/// <summary>判定结果。</summary>
/// <param name="Kind">要开口的场合。</param>
/// <param name="ItemId">场合为「日程前提醒」时，是那一条的 id；否则为空。</param>
/// <param name="PromiseId">场合为「委托到点」时，是哪一条委托；否则为空。</param>
/// <param name="Reason">没开口的原因。</param>
public sealed record ProactiveDecision(
    ProactiveKind Kind,
    Guid? ItemId,
    ProactiveSkipReason Reason,
    Guid? PromiseId = null)
{
    /// <summary>要不要开口。</summary>
    public bool ShouldSpeak => Kind != ProactiveKind.None;

    /// <summary>没开口。</summary>
    public static ProactiveDecision Skip(ProactiveSkipReason reason) =>
        new(ProactiveKind.None, null, reason);

    /// <summary>开口，且不是针对某一条。</summary>
    public static ProactiveDecision Speak(ProactiveKind kind) =>
        new(kind, null, ProactiveSkipReason.None);
}

/// <summary>
/// 判断"这一刻 AI 该不该主动开口"。纯函数，不碰数据库、不看系统时钟。
///
/// 【为什么判断要放在 Core 而不是客户端服务里】
/// 这是这个功能里唯一有资格被称为"逻辑"的部分：什么时候说、说几次、
/// 什么样算"连续很差"。放在客户端里就只能靠真机熬夜去试——
/// 早晨那条要等到早上八点才能验一次。做成纯函数，冒烟测试能把时钟拨到任意时刻，
/// 八点、二十一点、连着三天低完成率，几毫秒全验完。
/// </summary>
public static class ProactiveDecider
{
    /// <summary>
    /// 口吻的分界点：5 点起叫"早晨"，11 点起"下午"，18 点起"傍晚"。
    ///
    /// 【为什么这三个数是死的，不跟日界走（2026-12-05 拆开）】
    /// 以前 `DayStartHour = 5` 一个常量同时干两件事：算"今天是哪一天"、以及
    /// "几点起说早上好"。日界一变成可调（用户会设 4 点），4 点就会被叫成"早晨"——
    /// 凌晨四点说"早上好"是错的。所以口吻用固定的 5 / 11 / 18，
    /// 日界只负责日期归属（见 <see cref="ProactiveContext.DayStartHour"/>）。
    /// </summary>
    public const int GreetingMorningStart = 5;

    /// <summary>口吻分界：11 点起算"下午"。</summary>
    public const int GreetingAfternoonStart = 11;

    /// <summary>口吻分界：18 点起算"傍晚"。</summary>
    public const int GreetingEveningStart = 18;

    /// <summary>
    /// 晚间总结的默认时刻（21:30）。
    ///
    /// 【为什么可配】人的睡前时间差别很大；把它写死成 21:00，
    /// 对熬夜的人偏早、对早睡的人偏晚。范围 20:00–「日界那一刻的前一分钟」
    /// （见 <see cref="NormalizeEveningStart"/>）。
    /// </summary>
    public static readonly TimeOnly DefaultEveningStart = new(21, 30);

    /// <summary>晚间时间允许的范围下限（晚上八点收工，再早就不是"晚间总结"了）。</summary>
    public static readonly TimeOnly EveningEarliest = new(20, 0);

    /// <summary>
    /// 把用户填的晚间时间收进允许范围：[20:00, 日界那一刻)。
    ///
    /// 【为什么不是直接拒绝非法值】设置项来自策略库（字符串），历史值、手改值都可能越界。
    /// 收进边界比让整条判断崩掉好——最坏结果只是"时间不太合他意"，而不是"晚上不说话"。
    ///
    /// 【为什么上限是"日界那一刻"（2026-12-05）】
    /// 晚间总结必须落在**它自己那个逻辑日**里。日界 4 点时，
    /// 03:59 仍属于前一天的晚上，所以可以设；04:00 已经是新的一天，设了也永远说不出去。
    /// 日界 0 点 → 只能到 23:59。用户 12-05 的验收原话就是这个。
    ///
    /// 【为什么用"从日界起算的偏移"来比，而不是直接比大小】
    /// 允许区间跨越午夜（20:00–24:00 和 00:00–日界前）。直接比 21:30 与 23:59 这种
    /// 会漏掉 00:30，直接比 00:30 与 23:59 又会永远为真。换算成"离日界多少分钟"
    /// 之后，区间就变成一条直的，判断只有一句。
    /// </summary>
    public static TimeOnly NormalizeEveningStart(
        TimeOnly value, int dayStartHour = DayBoundary.DefaultStartHour)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);

        var offset = ((value.Hour * 60 + value.Minute) - hour * 60 + 24 * 60) % (24 * 60);
        var earliestOffset = ((EveningEarliest.Hour * 60) - hour * 60 + 24 * 60) % (24 * 60);

        return offset >= earliestOffset ? value : DefaultEveningStart;
    }

    /// <summary>
    /// 晚间时间能设到的最晚一刻（日界前一分钟）：日界 0 → 23:59，日界 4 → 03:59。
    /// 设置页拿它写一句"最晚能到 X"，也用它生成可点的档位。
    /// </summary>
    public static TimeOnly EveningLatestFor(int dayStartHour)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);
        var earliestOffset = ((EveningEarliest.Hour * 60) - hour * 60 + 24 * 60) % (24 * 60);
        var latestOffset = 24 * 60 - 1;

        // 日界 6 点时 20:00 已经越过了 05:59 的上限：这时"晚间"整个不成立，
        // 退回默认时刻，别返回一个比上限还晚的值。
        return latestOffset >= earliestOffset
            ? MinuteOfDay((hour * 60 + latestOffset) % (24 * 60))
            : DefaultEveningStart;
    }

    /// <summary>
    /// 把晚间时间收进 [20:00, 日界前一分钟]（设置页读取历史值或切换日界时用）。
    /// </summary>
    public static TimeOnly ClampEvening(TimeOnly value, int dayStartHour)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);

        int Offset(TimeOnly t) => ((t.Hour * 60 + t.Minute) - hour * 60 + 24 * 60) % (24 * 60);

        var earliest = Offset(EveningEarliest);
        var latest = Offset(EveningLatestFor(hour));
        var current = Offset(value);

        var clamped = current < earliest ? earliest : current > latest ? latest : current;
        return MinuteOfDay((hour * 60 + clamped) % (24 * 60));
    }

    private static TimeOnly MinuteOfDay(int minutes) => new(minutes / 60, minutes % 60);

    /// <summary>
    /// 这一刻打招呼该用什么口吻：早晨 / 下午 / 傍晚。
    ///
    /// 【为什么按这个切】5–11 说"早上好"不奇怪，11–18 再说就是错的；
    /// 18–21 是"今天还剩…"最自然的时段；21 点后并进晚间总结，不再单独打招呼。
    /// 这条规则写在 Core，界面/AI 不各写一遍。
    /// </summary>
    public static string GreetingSlot(DateTimeOffset now) => now.Hour switch
    {
        >= GreetingMorningStart and < GreetingAfternoonStart => "早晨",
        >= GreetingAfternoonStart and < GreetingEveningStart => "下午",
        _ => "傍晚"
    };

    /// <summary>日程前提醒提前多少分钟。</summary>
    public const int BeforeMinutes = 10;

    /// <summary>
    /// 两次开口之间至少隔多久。
    ///
    /// 【为什么需要这条】
    /// 早晨计划刚说完，紧接着一条日程前提醒，再紧接着晚间总结——
    /// 每一条单看都对，挤在一起就成了骚扰。而"软件开始烦人"这件事，
    /// 用户只需要烦一次就会把它关掉。
    /// </summary>
    public const int CooldownMinutes = 60;

    /// <summary>连续多少天算"一直很低"。</summary>
    public const int LowRateDays = 3;

    /// <summary>完成率低于多少算很低。</summary>
    public const double LowRateThreshold = 0.3;

    /// <summary>
    /// 判断这一刻该说什么。
    ///
    /// 【为什么按这个顺序检查】
    /// 时效越强的越靠前：日程前提醒晚一分钟就过期了，早晨计划晚一小时也还成立。
    /// 一次只回一条——宁可少说一句，也不要一次弹三条。
    /// </summary>
    public static ProactiveDecision Decide(ProactiveContext ctx)
    {
        if (!ctx.Enabled)
        {
            return ProactiveDecision.Skip(ProactiveSkipReason.Disabled);
        }

        var fired = ctx.FiredToday;

        // ① 日程前提醒：有时效性，最先判，而且**不受冷却管**。
        //
        // 【为什么它要跑在冷却前面】
        // 冷却本来是为了防"早晨说完了日程前提醒接着说"，
        // 但日程前提醒只在一个很窄的窗口里成立：提前 10 分钟之内。
        // 一旦被冷却挡掉，等冷却结束（60 分钟）窗口早就过去了，
        // 这条提醒**永远不会再响**——它不是"晚点说"，是"没了"。
        // 两条日程挨着开始时（9:00 和 9:30）就正好踩中这个坑。
        //
        // 它不需要冷却来限流：每条日程只提醒一次（见 BeforeKey），
        // 天然的上限就是"今天有几条带时刻的日程"。
        if (!fired.Contains(ProactiveKind.Before))
        {
            var due = ctx.Upcoming
                .Where(x => x.StartAt > ctx.Now
                            && x.StartAt - ctx.Now <= TimeSpan.FromMinutes(BeforeMinutes))
                .OrderBy(x => x.StartAt)
                .FirstOrDefault();

            if (due is not null)
            {
                return new ProactiveDecision(ProactiveKind.Before, due.ItemId, ProactiveSkipReason.None);
            }
        }

        // ② 委托到点：他让我问的事，到点了。**不受冷却管**——
        // 和日程前提醒同理，它只在"到点之后的一小段时间"里成立，
        // 被 60 分钟冷却挡掉就再也不会说了（委托还挂在账上，用户只会觉得它忘了）。
        // 它天然被限制：每条委托只开口一次，说完系统就结账。
        var dueDelegation = ctx.DueDelegations
            .OrderBy(x => x.DueAt)
            .FirstOrDefault();

        if (dueDelegation is not null)
        {
            return new ProactiveDecision(
                ProactiveKind.FollowUp, null, ProactiveSkipReason.None, dueDelegation.PromiseId);
        }

        // 冷却：刚说过就别再说。只管剩下那几种"什么时候说都行"的场合。
        if (ctx.LastFiredAt is { } last &&
            ctx.Now - last < TimeSpan.FromMinutes(CooldownMinutes))
        {
            return ProactiveDecision.Skip(ProactiveSkipReason.CoolingDown);
        }

        // ③ 晚间总结：到点后（或错过之后）第一次轮询就说。
        //
        // 【为什么晚间排在早晨前面判】
        // 21 点后不再单独打招呼（设计定稿 E1）。如果先判早晨，
        // 一个晚上 22 点才打开电脑的人会先收到"今天你有…"，然后才收到总结——
        // 同一件事说两遍，而且第一句还是错的。
        if (!fired.Contains(ProactiveKind.Evening) && IsEveningDue(ctx.Now, ctx.EveningStart, ctx.DayStartHour))
        {
            return ProactiveDecision.Speak(ProactiveKind.Evening);
        }

        // ④ 第一次打招呼：今天还没打过 + 现在他人在。
        //   不设"几点到几点"的窗口，问的是"今天第一次看见他"。
        if (!fired.Contains(ProactiveKind.Morning)
            && ctx.ActiveNow
            && !IsEveningDue(ctx.Now, ctx.EveningStart, ctx.DayStartHour))
        {
            return ProactiveDecision.Speak(ProactiveKind.Morning);
        }

        // ⑤ 连续几天完成率很低。
        if (!fired.Contains(ProactiveKind.LowRate) && IsConsistentlyLow(ctx.RecentDays))
        {
            return ProactiveDecision.Speak(ProactiveKind.LowRate);
        }

        return ProactiveDecision.Skip(ProactiveSkipReason.NothingToSay);
    }

    /// <summary>
    /// 这一刻该不该说晚间总结了。
    ///
    /// 【为什么不能直接比"当前时刻 ≥ 21:30"】
    /// 晚间时间允许设到半夜之后（20:00–02:00）。设成 00:30 时，
    /// 直接比时间大小会在当晚 20:00 就判成"到点了"（20:00 ≥ 00:30 为真）。
    /// 所以要把它锚在**逻辑日的起点**上：先算出今天的 5:00，
    /// 再加上"晚间时刻离起点多久"（20:00–24:00 是当天内，00:00–02:00 属于次日凌晨）。
    /// 错过也不补发到第二天：凌晨 5 点一过，逻辑日就换了。
    /// </summary>
    public static bool IsEveningDue(
        DateTimeOffset now, TimeOnly eveningStart, int dayStartHour = DayBoundary.DefaultStartHour)
    {
        var hour = DayBoundary.ClampSetting(dayStartHour);
        var start = NormalizeEveningStart(eveningStart, hour);

        var minutesFromDayStart = ((start.Hour * 60 + start.Minute) - hour * 60 + 24 * 60) % (24 * 60);

        // 先找到"现在属于哪个逻辑日"（日界之前的小时仍算前一天），
        // 否则 00:35 在日界 4 点时会被算成新一天的开头，晚间就永远判不到点。
        var (dayStart, _) = DayBoundary.RangeOf(DayBoundary.Resolve(now, hour), hour);
        var dueAt = dayStart.AddMinutes(minutesFromDayStart);

        return now >= dueAt;
    }

    /// <summary>
    /// 最近是不是连着几天都很低。
    ///
    /// 【为什么空一天不算低】
    /// 一天没排任何事，完成率是 0（分母为零时按 0 算）。
    /// 要是把这种天算进"连续很差"，那周末休息两天之后，
    /// 周一一大早就会迎面撞上一句"你最近三天什么都没做成"——
    /// 它没错，但它会让人立刻把这个软件关掉。
    /// 所以要求：这几天每天都**确实排了事**，而且做出来的少于三成。
    /// </summary>
    public static bool IsConsistentlyLow(IReadOnlyList<ProactiveDayRatio> recentDays)
    {
        if (recentDays.Count < LowRateDays)
        {
            return false;
        }

        // 只看最后几天：传进来可能是一个月的量，判断"连续"只需要最近那几段。
        var window = recentDays.Skip(Math.Max(0, recentDays.Count - LowRateDays)).ToList();

        return window.All(d => d.Total > 0 && (double)d.Done / d.Total < LowRateThreshold);
    }
}
