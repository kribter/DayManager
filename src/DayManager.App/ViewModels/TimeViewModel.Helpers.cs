using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Services;
using DayManager.Core.Ai;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Intervention;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// TimeViewModel 的一部分（区间与标题 / 图表 / 应用排行 / 格式化这些纯计算）。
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

    // ================= 图表 =================

    private async Task<IReadOnlyList<BarItem>> BuildHourlyBarsAsync(DateOnly day)
    {
        var hourly = await _usage.GetHourlyAsync(day);

        var bars = new List<BarItem>(24);
        for (var hour = 0; hour < 24; hour++)
        {
            // 24 根柱子如果每根都标数字会糊成一片，每三小时标一个。
            var label = hour % 3 == 0 ? hour.ToString() : string.Empty;
            bars.Add(new BarItem(label, hourly[hour]));
        }

        return bars;
    }

    /// <summary>
    /// 按天/按月的柱子。区间里没有记录的那些天要补 0，
    /// 否则柱子会挤在一起，看着像"这几天连在一起用了很久"。
    /// </summary>
    private IReadOnlyList<BarItem> BuildDayBars(UsageRange range, DateOnly from, DateOnly to)
    {
        // 柱子画的也是"有着落的时间"，和上面的总时长同一个口径：
        // 否则某天只做了纸质作业、没开电脑，柱子上会是 0，
        // 看着像那天什么都没干。
        var byDay = range.Days.ToDictionary(x => x.Day, x => x.AccountedSeconds);

        if (Span == UsageSpan.Year)
        {
            var months = new List<BarItem>(12);
            for (var month = 1; month <= 12; month++)
            {
                var seconds = range.Days
                    .Where(x => x.Day.Month == month)
                    .Sum(x => x.AccountedSeconds);

                months.Add(new BarItem($"{month}", seconds));
            }

            return months;
        }

        var bars = new List<BarItem>();
        var isWeek = Span == UsageSpan.Week;

        for (var day = from; day < to; day = day.AddDays(1))
        {
            var seconds = byDay.TryGetValue(day, out var s) ? s : 0;

            // 周视图标周一/周三…，月视图每五天标一个日子。
            var label = isWeek
                ? (day.DayOfWeek == DayOfWeek.Monday ? "一" : string.Empty)
                : (day.Day == 1 || day.Day % 5 == 0 ? day.Day.ToString() : string.Empty);

            bars.Add(new BarItem(label, seconds));
        }

        // 周视图只标了"一"，太孤单，把最后一天补成"日"当刻度终点。
        if (isWeek && bars.Count > 0)
        {
            bars[^1] = bars[^1] with { Label = "日" };
        }

        return bars;
    }

    // ================= 应用排行 =================

    private static IEnumerable<AppUsageRow> BuildAppRows(
        UsageRange range,
        IReadOnlyDictionary<string, AppKind> rules)
    {
        const int TopCount = 8;

        // 【2026-12-12 走查 #12】不到 1 分钟的不要列。
        // 实测「用在哪」连着四条「不到 1 分钟」：那是系统在后台闪了一下的窗口，
        // 不是他在用。这种行占着地方，把真正用得久的应用往下挤。
        var visible = range.Apps.Where(a => a.Seconds >= 60).ToList();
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

        if (visible.Count > TopCount)
        {
            var rest = visible.Skip(TopCount).ToList();
            yield return new AppUsageRow(
                // 这一行是汇总，不对应任何进程，所以 AppId 留空、不能标记。
                string.Empty,
                $"其余 {rest.Count} 个应用",
                FormatDuration(rest.Sum(x => x.Seconds)),
                max == 0 ? 0 : (double)rest.Sum(x => x.Seconds) / max,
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

    /// <summary>弹一句话给主人看（和错误提示同一套习惯，别一个用 Alert 一个用别的东西）。</summary>
    private static async Task ShowMessageAsync(string title, string message)
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is not null)
        {
            await page.DisplayAlertAsync(title, message, "好");
        }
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
