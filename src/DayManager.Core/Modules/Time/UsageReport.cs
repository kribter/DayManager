using DayManager.Core.Enums;
using DayManager.Core.Planning;

namespace DayManager.Data.Repositories;

/// <summary>一个应用在一天里用了多久。</summary>
public record AppUsage(string AppId, string DisplayName, int Seconds, bool IsEntertainment);

/// <summary>
/// 一天（或某个时间桶）里的使用情况。
///
/// TotalSeconds 只是"坐在屏幕前的秒数"；
/// 要看"这一天有多少时间是有着落的"得用 AccountedSeconds——
/// 它把没开电脑但计了时的那部分也算了进来（见 UsageRepository.GetRangeAsync）。
/// </summary>
public record UsageSlice(
    DateOnly Day,
    int TotalSeconds,
    int EntertainmentSeconds,
    int SessionCount,
    int AccountedSeconds);

/// <summary>
/// 一段时间里的全部统计。时间页的四张图都从这一份数据里出。
///
/// 【TotalSeconds 和 AccountedSeconds 有什么区别】
///   TotalSeconds      —— 设备前的净使用时长。它回答"坐在屏幕前多久"。
///   AccountedSeconds  —— 再加上"没开电脑但计了时的"那部分，重叠只算一次。
///                        它回答"这一天有多少时间是有着落的"。
/// 判断"他是不是在逃避"要看后者：只看前者的话，
/// 他做纸上练习的两小时在统计里等于不存在，娱乐占比必然被高估。
/// </summary>
public record UsageRange(
    int TotalSeconds,
    int EntertainmentSeconds,
    int WorkSeconds,
    int AccountedSeconds,
    int SessionCount,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    IReadOnlyList<UsageSlice> Days,
    IReadOnlyList<AppUsage> Apps)
{
    public static UsageRange Empty { get; } = new(
        0, 0, 0, 0, 0, null, null, Array.Empty<UsageSlice>(), Array.Empty<AppUsage>());
}

/// <summary>
/// 一天的汇总。
///
/// 【为什么分成三个时长，而不是只给一个"总计"】
/// 只给一个总数，读它的人（AI）无从判断这个数覆盖了他一天的多少，
/// 于是会拿娱乐时长去除以它、得出"他今天一半时间在玩"这种结论。
/// 把"屏幕前"和"计了时的"分开给，盲区就是明摆着的：
/// 两个都不覆盖的时间（吃饭、睡觉、出门）系统本来就看不见。
/// </summary>
public record DayUsageSummary(
    int TotalSeconds,
    int EntertainmentSeconds,
    int WorkSeconds,
    int AccountedSeconds,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    int SessionCount);

/// <summary>
/// 时间页的两个档位（2026-12-23 轻做）。
///
/// 旧的日 / 周 / 月 / 年四档和翻页都拿掉了：这轮只回答"今天 / 这周我的时间去哪了"。
/// 枚举放在 Core 里，是因为取数区间（<see cref="UsageReport.PeriodRange"/>）和页面共享同一个概念，
/// 纯函数也能被冒烟直接真跑，不必只靠读 App 源码。
/// </summary>
public enum UsageSpan
{
    Today,
    Week
}

/// <summary>
/// 时间页的纯计算与文案口径（不碰库、不看系统时钟）。
///
/// 【为什么放在 Core 而不是 Data / ViewModel】
/// 「今天从日界几点起」「三段怎么拆」「排行怎么合并零头」「哪句文案什么时候出现」
/// 都是最容易写错、又最该被行为断言覆盖的部分。
/// ViewModel 只负责把它们的结果绑到界面；冒烟可以对这里的纯函数逐条真跑。
/// </summary>
public static class UsageReport
{
    /// <summary>不到 1 分钟的窗口算"零头"，不单列，合进「其余」行。</summary>
    public const int ShortAppThresholdSeconds = 60;

    /// <summary>应用排行单列前 5 名；第 6 名起并入「其余」。</summary>
    public const int TopAppCount = 5;

    /// <summary>一周之首 = 周一（中国习惯；周末属于刚过去的那一周）。</summary>
    public static DateOnly WeekStart(DateOnly day)
    {
        // DayOfWeek 里周日是 0，要先挪成"周一 = 0"再回退。
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    /// <summary>
    /// 时间页某一档要取数的时刻区间 [Start, End)：End 永远是"现在"。
    ///
    /// 【今天】从今天（按日界归天）的日界时刻到现在；凌晨 4 点前打开，"今天"还是前一天。
    /// 【这周】从本周一（先按日界归天）的 04:00 到现在；周一 4 点前还算上周。
    ///   所以这里不是"最近 7 天"，也不是自然周一的 00:00。
    /// 两个档位都只指"当前"，没有翻历史——每次刷新用新的 now 现算，跨日界 / 跨周一自动跟上。
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End) PeriodRange(
        UsageSpan span, DayClock clock, DateTimeOffset now)
    {
        var today = clock.Resolve(now);
        var firstDay = span == UsageSpan.Week ? WeekStart(today) : today;
        return (clock.RangeOf(firstDay).Start, now);
    }

    public static string WeekdayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

    /// <summary>
    /// 总时长卡副行：今天 = 「12 月 23 日 周三」（实际日期 + 周几，不是"今天"两个字）；
    /// 这周 = 「本周 · 12 月 21 日至今」（周一的月日）。
    /// 日期取"按日界归天后的今天"，不是自然日。
    /// </summary>
    public static string BuildSubtitle(UsageSpan span, DayClock clock, DateTimeOffset now)
    {
        var today = clock.Resolve(now);
        if (span == UsageSpan.Week)
        {
            var monday = WeekStart(today);
            return $"本周 · {monday.Month} 月 {monday.Day} 日至今";
        }

        return $"{today.Month} 月 {today.Day} 日 {WeekdayName(today.DayOfWeek)}";
    }

    /// <summary>
    /// 这个应用现在算什么。规则表里有的以用户标记为准，否则按记录时快照（IsEntertainment）。
    ///
    /// 【口径必须和 UsageRepository 的 IsFun 一致】
    /// 汇总的娱乐时长、应用行尾的分类标记、归类浮层的选中态读的是同一套判断；
    /// 两处各写一遍就会出现"分类说娱乐、徽章说其他"。
    /// </summary>
    public static AppKind ResolveKind(AppUsage app, IReadOnlyDictionary<string, AppKind> rules)
    {
        if (rules.TryGetValue(app.AppId, out var marked))
        {
            return marked;
        }

        return app.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral;
    }

    /// <summary>
    /// 把「总时长」拆成工作 / 娱乐 / 其他三段（旧的三段拆法，2026-12-23 照搬）。
    ///
    /// 工作 = max(任务计时, 标成工作的应用)；
    /// 娱乐 = max(按记录算的娱乐时长, 标成娱乐的应用)，且不超过「总时长 − 工作」；
    /// 其他 = 余下；三者相加 = AccountedSeconds（有计时时它算进工作）。
    ///
    /// 【为什么两路取 max 而不是相加】
    /// 边开着编辑器边计时，同一分钟两路都会记；相加就重复计了。
    /// 【为什么娱乐要再截一次】
    /// 两套口径各自取 max 后可能超过总时长，截掉后 other 才是"余下"，三段才加得回来。
    /// </summary>
    public static UsageCategorySplit SplitCategories(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        var workApps = 0;
        var entertainmentApps = 0;
        foreach (var app in range.Apps)
        {
            switch (ResolveKind(app, rules))
            {
                case AppKind.Work:
                    workApps += app.Seconds;
                    break;
                case AppKind.Entertainment:
                    entertainmentApps += app.Seconds;
                    break;
            }
        }

        var work = Math.Max(range.WorkSeconds, workApps);
        var entertainment = Math.Max(range.EntertainmentSeconds, entertainmentApps);
        entertainment = Math.Min(entertainment, Math.Max(0, range.AccountedSeconds - work));
        var other = Math.Max(0, range.AccountedSeconds - work - entertainment);

        return new UsageCategorySplit(work, entertainment, other);
    }

    /// <summary>
    /// 把秒数说成人话（沿用旧 FormatDuration 口径）。
    ///
    /// 0 / 负 → 「0 分钟」；不足 1 分钟 → 「不到 1 分钟」；不到 1 小时 → 「42 分钟」；
    /// 整小时 → 「3 小时」；否则 → 「3 小时 12 分」。
    /// </summary>
    public static string FormatDuration(int seconds)
    {
        if (seconds <= 0)
        {
            return "0 分钟";
        }

        var totalMinutes = seconds / 60;
        if (totalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours == 0)
        {
            return $"{minutes} 分钟";
        }

        return minutes == 0 ? $"{hours} 小时" : $"{hours} 小时 {minutes} 分";
    }

    /// <summary>
    /// 分类行的占比文案：整数百分比，向下取整（旧娱乐占比就这么算）；
    /// 有记录但不足 1% 时写「不到 1%」，不把十分钟说成 0%。
    /// </summary>
    public static string FormatPercent(int partSeconds, int totalSeconds)
    {
        if (partSeconds <= 0 || totalSeconds <= 0)
        {
            return "0%";
        }

        // 用 long 算乘法，避免大数溢出 int。
        var percent = partSeconds * 100L / totalSeconds;
        return percent < 1 ? "不到 1%" : $"{percent}%";
    }

    /// <summary>
    /// 总时长卡里的「其中任务计时 X 分」：仅当任务计时 &gt; 0 且 ≠ 总时长时才写。
    ///
    /// 【为什么相等时不写】
    /// 相等时两个数字一模一样（"20 小时 9 分 · 任务计时 20 小时 9 分"），
    /// 说两遍只会让人以为页面算错了；"其中"也点明它是总时长的一部分。
    /// </summary>
    public static string BuildTaskTimeNote(UsageRange range)
    {
        if (range.WorkSeconds <= 0 || range.WorkSeconds == range.AccountedSeconds)
        {
            return string.Empty;
        }

        return $"其中任务计时 {FormatDuration(range.WorkSeconds)}";
    }

    /// <summary>
    /// 应用排行：只算屏幕前的应用时长（任务计时没有"应用"）。
    ///
    /// 【2026-12-23 轻做规则】
    /// - 按用时降序，前 5 名各一行（序号 + 名字 + 时长 + 细条 + 工作/娱乐标记，其他不标）；
    /// - 其余（第 6 名起 + 不到 1 分钟的零头）合并成一行「其余 N 个应用 · X 分钟」；
    ///   零碎时间不凭空消失；**全部应用都不到 1 分钟时，也照样出这一行**（旧实现会整块消失）；
    /// - 细条按第 1 名归一（表达"谁占大头"，不是占总时长百分比），不是按总时长。
    /// </summary>
    public static IReadOnlyList<AppRankRow> BuildRanking(
        UsageRange range,
        IReadOnlyDictionary<string, AppKind> rules,
        int topCount = TopAppCount)
    {
        if (topCount < 0)
        {
            topCount = 0;
        }

        // 先按用时降序排一遍：后面「前 5 个是前缀、其余是后面的全部」这个前提才成立。
        var ordered = range.Apps.OrderByDescending(a => a.Seconds).ToList();
        var visible = ordered.Where(a => a.Seconds >= ShortAppThresholdSeconds).ToList();
        var top = visible.Take(topCount).ToList();

        // 其余 = 前 5 个之外的全部应用（第 6 名起的 + 不到 1 分钟的零头）。
        // ordered 已按时长降序，且 top 是它的前缀，直接 Skip(top.Count) 即可；
        // top 为空（所有应用都不到 1 分钟）时 rest 就是全部应用——不能被当成"没有排行"。
        var rest = ordered.Skip(top.Count).ToList();

        var rows = new List<AppRankRow>();
        if (ordered.Count == 0)
        {
            return rows;
        }

        var max = ordered[0].Seconds;

        for (var i = 0; i < top.Count; i++)
        {
            var app = top[i];
            rows.Add(new AppRankRow(
                app.AppId,
                app.DisplayName,
                app.Seconds,
                max <= 0 ? 0 : (double)app.Seconds / max,
                ResolveKind(app, rules),
                i + 1,
                IsRest: false,
                FormatDuration(app.Seconds)));
        }

        if (rest.Count > 0)
        {
            var restSeconds = rest.Sum(x => x.Seconds);
            rows.Add(new AppRankRow(
                // 这一行是汇总，不对应任何进程，所以 AppId 留空、没有序号、没有徽章和细条。
                string.Empty,
                $"其余 {rest.Count} 个应用 · {FormatDuration(restSeconds)}",
                restSeconds,
                0,
                AppKind.Neutral,
                0,
                IsRest: true,
                string.Empty));
        }

        return rows;
    }
}

/// <summary>分类卡三段（秒）。三者相加 = 总时长；占比 = 该段 / 总时长。</summary>
public record UsageCategorySplit(int WorkSeconds, int EntertainmentSeconds, int OtherSeconds)
{
    public int TotalSeconds => WorkSeconds + EntertainmentSeconds + OtherSeconds;
}

/// <summary>
/// 应用排行里的一行（纯数据，颜色 / 徽章样式在 App 侧映射）。
/// Ratio 按第 1 名归一；汇总行没有序号、时长列、徽章和细条（IsRest = true）。
/// </summary>
public record AppRankRow(
    string AppId,
    string Name,
    int Seconds,
    double Ratio,
    AppKind Kind,
    int Rank,
    bool IsRest,
    string DurationText)
{
    public bool HasDuration => !IsRest;

    public string BadgeText => IsRest
        ? string.Empty
        : Kind switch
        {
            AppKind.Work => "工作",
            AppKind.Entertainment => "娱乐",
            _ => string.Empty
        };

    public bool HasBadge => BadgeText.Length > 0;
}
