using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// TimeViewModel 的一部分（区间与标题 / 应用排行 / 格式化这些纯计算）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class TimeViewModel
{
    // ================= 区间与标题 =================

    private (DateOnly From, DateOnly To) Range() => Span switch
    {
        UsageSpan.Day => (_anchor, _anchor.AddDays(1)),
        // 周一为一周之首：中国习惯，而且"这周做了多少"的问题里，
        // 周末属于刚刚过去的那一周，不是新一周的开头。
        UsageSpan.Week => (WeekStart(_anchor), WeekStart(_anchor).AddDays(7)),
        UsageSpan.Month => (new DateOnly(_anchor.Year, _anchor.Month, 1),
                            new DateOnly(_anchor.Year, _anchor.Month, 1).AddMonths(1)),
        _ => (new DateOnly(_anchor.Year, 1, 1), new DateOnly(_anchor.Year + 1, 1, 1))
    };

    private static DateOnly WeekStart(DateOnly day)
    {
        // DayOfWeek 里周日是 0，要先挪成"周一 = 0"再回退。
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    private string BuildTitle(DateOnly from, DateOnly to)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        switch (Span)
        {
            case UsageSpan.Day:
                var name = from == today ? "今天" : WeekdayName(from.DayOfWeek);
                return $"{from.Month}月{from.Day}日 {name}";

            case UsageSpan.Week:
                var end = to.AddDays(-1);
                return $"{from.Month}月{from.Day}日 – {end.Month}月{end.Day}日";

            case UsageSpan.Month:
                return $"{from.Year}年{from.Month}月";

            default:
                return $"{from.Year}年";
        }
    }

    private static string WeekdayName(DayOfWeek day) => day switch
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
    /// 能不能往后翻。
    ///
    /// 【为什么不让翻到未来】
    /// 未来的时间是 0，翻过去只有一片空白和"你今天什么都没做"的错觉。
    /// 一个统计页面不该能制造出这种画面。
    /// </summary>
    private bool CanMoveNext()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);

        return Span switch
        {
            UsageSpan.Day => _anchor < today,
            UsageSpan.Week => WeekStart(_anchor).AddDays(7) <= today,
            UsageSpan.Month => new DateOnly(_anchor.Year, _anchor.Month, 1) < new DateOnly(today.Year, today.Month, 1),
            _ => _anchor.Year < today.Year
        };
    }

    // 【2026-12-15 UI 瘦身】这里原来还有柱状图数据的两段（逐小时一段 / 按天按月一段）。
    // 页面上早就没有柱子了（只剩一个悬空的说明标签），已随标题和柱子数据属性一起删掉。

    // ================= 应用排行 =================

    private static IEnumerable<AppUsageRow> BuildAppRows(
        UsageRange range,
        IReadOnlyDictionary<string, AppKind> rules)
    {
        const int TopCount = 5;

        // 【2026-12-12 走查 #12】不到 1 分钟的不要列。
        // 实测「用在哪」连着四条「不到 1 分钟」：那是系统在后台闪了一下的窗口，
        // 不是他在用。这种行占着地方，把真正用得久的应用往下挤。
        //
        // 【2026-12-15 UI 瘦身】三处一起改：
        //   1. 只列前 5 个（原来前 8 个）——卡片高度原来约 620，目标约 420；
        //   2. 其余（第 6 名起的，含被上面过滤掉的不到 1 分钟窗口）合并成一行
        //      「其余 N 个应用 · X 分钟」，零碎时间不再凭空消失；
        //   3. 行内「标记」按钮已删（在 XAML 里），改分类统一走右上角「应用名单」。
        // 先按用时降序排一遍，后面「前 5 个是前缀、其余是后面的全部」这个前提才成立。
        var ordered = range.Apps.OrderByDescending(a => a.Seconds).ToList();
        var visible = ordered.Where(a => a.Seconds >= 60).ToList();
        var top = visible.Take(TopCount).ToList();
        if (top.Count == 0)
        {
            yield break;
        }

        // 条形长度按"第一名"归一：这里要表达的是"谁占大头"，
        // 而不是"你用了百分之几的时间"——后者会把所有条都压得很短，看不出差别。
        var max = top[0].Seconds;

        foreach (var app in top)
        {
            yield return new AppUsageRow(
                app.AppId,
                app.DisplayName,
                FormatDuration(app.Seconds),
                max == 0 ? 0 : (double)app.Seconds / max,
                ResolveKind(app, rules));
        }

        // 其余 = 前 5 个之外的全部应用（第 6 名起的 + 不到 1 分钟的）。
        // 因为 ordered 已按时长降序，且 top 是它的前缀，直接 Skip(top.Count) 即可。
        var rest = ordered.Skip(top.Count).ToList();
        if (rest.Count > 0)
        {
            var restSeconds = rest.Sum(x => x.Seconds);

            yield return new AppUsageRow(
                // 这一行是汇总，不对应任何进程，所以 AppId 留空。
                string.Empty,
                $"其余 {rest.Count} 个应用 · {FormatDuration(restSeconds)}",
                // 用时已经写进名字里了，时长列留空（XAML 里由 HasDuration 藏掉）。
                string.Empty,
                max == 0 ? 0 : (double)restSeconds / max,
                AppKind.Neutral);
        }
    }

    /// <summary>
    /// 这个应用现在算什么。规则表里有的以用户标记为准，否则问内置名单。
    ///
    /// 【为什么判断本身写在 Core 里，这里只做一次查表】
    /// 干预引擎用的是同一个判断（<see cref="EntertainmentApps.Classify"/>）。
    /// 两处各写一遍的话，会出现"时间页标着娱乐、干预却不拦"，
    /// 而且两边都不报错——只能靠人拿两个页面对比才发现。
    /// </summary>
    internal static AppKind ResolveKind(AppUsage app, IReadOnlyDictionary<string, AppKind> rules)
    {
        // 【2026-12-05：徽章不再自己问内置名单，而是读汇总那份"算不算"】
        // 顶部/环图/AI 读的都是 UsageRepository 算出来的同一个布尔值（规则优先、
        // 没规则按会话快照）。徽章如果自己再调一次 Classify，就会出现
        // "环图说娱乐、徽章说中性"的老问题——同一个页面三个口径。
        if (rules.TryGetValue(app.AppId, out var marked))
        {
            return marked;
        }

        return app.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral;
    }

    /// <summary>
    /// 只按名字判（应用名单里那些"这次没用过"的行用）。
    /// 它们不参与统计，这里的 Kind 只是让名单看起来有依据，不与任何数字挂钩。
    /// </summary>
    internal static AppKind ResolveKindByName(string appId, IReadOnlyDictionary<string, AppKind> rules)
    {
        if (rules.TryGetValue(appId, out var marked))
        {
            return marked;
        }

        return EntertainmentApps.Classify(appId, marked: null);
    }

    // ================= 格式化 =================

    /// <summary>
    /// 娱乐时长那句：「娱乐 10 分钟（不到 1%）」/「娱乐 1 小时 20 分（占 12%）」。
    ///
    /// 【为什么不再把分母写进括号】
    /// 摘要卡上紧挨着大数字的那句口径已经说了这是"有记录的时间"；
    /// 这里再写一遍分母的名字，一句话里同一个意思出现两次。括号里的占比保留，句式压短。
    ///
    /// 【为什么不足 1% 不取整成 0】
    /// 10 分钟 / 20 小时 9 分 ≈ 0.8%，整数除法会把占比取整成 0——
    /// 明明有 10 分钟娱乐，却显示成零，看着像统计坏了。不足 1% 就直说"不到 1%"。
    /// 娱乐确实是 0 分钟时百分比没有意义，干脆不写。
    /// </summary>
    internal static string BuildEntertainmentText(int entertainmentSeconds, int accountedSeconds)
    {
        if (accountedSeconds <= 0)
        {
            return string.Empty;
        }

        var text = $"娱乐 {FormatDuration(entertainmentSeconds)}";
        if (entertainmentSeconds <= 0)
        {
            return text;
        }

        // 用 long 算乘法：年视图里有记录的时间可能上千万秒，乘 100 会溢出 int。
        var percent = entertainmentSeconds * 100L / accountedSeconds;
        return percent < 1
            ? text + "（不到 1%）"
            : text + $"（占 {percent}%）";
    }

    /// <summary>
    /// 把秒数说成人话。
    ///
    /// 【为什么不是「3.2 小时」】
    /// "3.2 小时"要心算才知道是 3 小时 12 分，而人对自己时间的记忆是"三个多小时"。
    /// 分钟级的数字看得见、对得上，也更容易和自己的感受比对。
    /// </summary>
    internal static string FormatDuration(int seconds)    {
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

    private static async Task ReportErrorAsync(Exception ex)
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is not null)
        {
            await page.DisplayAlertAsync("出错了", ex.Message, "好");
        }
    }
}
