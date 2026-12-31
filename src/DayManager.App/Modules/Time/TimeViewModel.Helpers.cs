using DayManager.Core.Enums;
using DayManager.Core.Common;
using DayManager.Core.Modules.Time;

namespace DayManager.App.Modules.Time;

/// <summary>
/// TimeViewModel 的一部分：把 Data 层纯函数的结果映射成界面行
/// （颜色 / 徽章 / 细条比例），以及出错提示。
///
/// 【为什么纯计算不在这里】
/// 三段拆法、排行合并零头、占比、副行日期都在 <see cref="UsageReport"/>（Data 层）里，
/// 那样冒烟能直接真跑；这里只做"数据 → 控件行"的最后一层翻译。
/// </summary>
public partial class TimeViewModel
{
    // 三种分类色沿用旧分类那三块：工作钢蓝、娱乐暖橙、其他浅灰蓝。
    internal static readonly Color WorkCategoryColor = Color.FromArgb("#3F6FB5");
    internal static readonly Color EntertainmentCategoryColor = Color.FromArgb("#E3A857");
    internal static readonly Color OtherCategoryColor = Color.FromArgb("#C9D2DC");

    /// <summary>
    /// 分类卡的行：工作 / 娱乐 / 其他，按旧三段拆法；占比为 0 的行不出现。
    /// 细条满格 = 该段 / 总时长（不是按第一名归一——那是排行的口径）。
    /// </summary>
    internal static List<UsageCategoryRow> BuildCategoryRows(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        var split = UsageReport.SplitCategories(range, rules);
        var total = range.AccountedSeconds;
        var rows = new List<UsageCategoryRow>();

        void Add(string label, int seconds, Color color)
        {
            if (seconds <= 0)
            {
                return;
            }

            rows.Add(new UsageCategoryRow(
                label,
                UsageReport.FormatDuration(seconds),
                UsageReport.FormatPercent(seconds, total),
                total <= 0 ? 0 : (double)seconds / total,
                color));
        }

        Add("工作", split.WorkSeconds, WorkCategoryColor);
        Add("娱乐", split.EntertainmentSeconds, EntertainmentCategoryColor);
        Add("其他", split.OtherSeconds, OtherCategoryColor);
        return rows;
    }

    /// <summary>
    /// 应用排行的行：只有屏幕前的应用时长（计时没有"应用"），前 5 名 + 其余一行。
    /// 规则见 <see cref="UsageReport.BuildRanking"/>。
    /// </summary>
    internal static List<AppUsageRow> BuildAppRows(
        UsageRange range, IReadOnlyDictionary<string, AppKind> rules)
    {
        return UsageReport.BuildRanking(range, rules)
            .Select(r => new AppUsageRow(r.AppId, r.Name, r.DurationText, r.Ratio, r.Kind, r.Rank, r.IsRest))
            .ToList();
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
