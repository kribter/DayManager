using System;

namespace DayManager.Core.Modules.Schedule;

/// <summary>某一天「完成任务的实际耗时合计」（分钟）。容量校准的原始样本。</summary>
public sealed record CapacityDay(DateOnly Day, int ActualMinutes);

/// <summary>容量校准这一次该做什么。</summary>
public enum CapacityOutcome
{
    /// <summary>什么都不用做。</summary>
    None = 0,

    /// <summary>自动校准把容量调成了新值。</summary>
    Applied = 1,

    /// <summary>手动值到期、而且和实际差得多：先问一句，别擅自改。</summary>
    Ask = 2
}

/// <summary>容量校准的输入（全是值，不碰库、不碰时钟）。</summary>
public sealed record CapacityInput(
    DateOnly Today,
    int CurrentMinutes,
    int? ManualMinutes,
    DateOnly? ManualUntil,
    bool Fixed,
    DateOnly? LastCalibratedOn,
    IReadOnlyList<CapacityDay> Days);

/// <summary>容量校准的结论。</summary>
public sealed record CapacityDecision(
    CapacityOutcome Outcome,
    int EffectiveMinutes,
    bool ClearManualAnchor,
    bool SetLastCalibrated,
    int? AskOldMinutes = null,
    int? AskTargetMinutes = null,
    string? Reason = null);

/// <summary>
/// 容量校准：用「最近 14 天完成任务的实际耗时」中位数，缓慢调整"一天大概能做事多久"。
///
/// 【为什么不用屏幕使用记录】
/// 那里面含浏览网页、摸鱼；用它估产能会系统性偏高，然后继续劝你做超量的事。
/// 用"完成的任务实际花了多久"更接近"这一天真的做成了多少"。
///
/// 【规则（交接单 2026-12-04 §七 B）】
/// - 窗口：最近 14 天（7 天太抖，30 天太慢）；只看有记录的天；
/// - 指标：每天完成任务实际耗时合计的**中位数**；
/// - 幅度：每次最多调 15%，一周最多一次；
/// - 不调：样本 &lt; 7 天；最近连续 3 天以上无记录（放假/生病）；
/// - 手动值 = 锚点 + 期限：期限内不覆盖；到期恢复自动；
///   到期若与手动值差得多，先问一句「你设的 X 小时，最近两周实际只做到 Y 小时，要改吗？」；
/// - 固定开关：开了就完全不自动调。
///
/// 【为什么做成纯函数】
/// 这些边界（样本不够、连续空白、15% 封顶、锚点到期、一周一次）在实机上要等两周才碰得到一次，
/// 靠手测根本验不过来。逻辑放在这里，冒烟里换个日期就能把每条规则走一遍。
/// </summary>
public static class CapacityCalibration
{
    public const int WindowDays = 14;
    public const int MinSampleDays = 7;

    /// <summary>最近连续这么多天没有完成记录，就认为不在正常状态（放假/生病），不调。</summary>
    public const int TrailingBlankLimit = 3;

    /// <summary>每次最多调 15%。</summary>
    public const double MaxStepRatio = 0.15;

    /// <summary>到期时，和手动值差到多少才值得问一句（相对比例）。</summary>
    public const double AskDiffRatio = 0.25;

    /// <summary>绝对值差太小（比如 10 分钟）就不问，问了也是烦。</summary>
    public const int AskMinDiffMinutes = 30;

    /// <summary>取窗口：今天之前回顾 14 天（不含今天——今天还没过完）。</summary>
    public static IReadOnlyList<CapacityDay> Window(IReadOnlyList<CapacityDay> days, DateOnly today)
    {
        var from = today.AddDays(-WindowDays);
        var to = today.AddDays(-1);

        return days
            .Where(d => d.Day >= from && d.Day <= to)
            .OrderBy(d => d.Day)
            .ToList();
    }

    /// <summary>
    /// 窗口内「有记录的天」的中位数。样本天 = 当天实际耗时 &gt; 0 的天数。
    /// 没有样本时返回 null。
    /// </summary>
    public static int? Median(IReadOnlyList<CapacityDay> window, out int sampleDays)
    {
        var values = window
            .Where(d => d.ActualMinutes > 0)
            .Select(d => d.ActualMinutes)
            .OrderBy(x => x)
            .ToList();

        sampleDays = values.Count;

        if (values.Count == 0)
        {
            return null;
        }

        var mid = values.Count / 2;
        var median = values.Count % 2 == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) / 2.0;

        return (int)Math.Round(median, MidpointRounding.AwayFromZero);
    }

    /// <summary>从昨天往前数，连续多少天没有完成记录（只在窗口内数）。</summary>
    public static int TrailingBlankDays(IReadOnlyList<CapacityDay> window, DateOnly today)
    {
        var byDay = window.ToDictionary(d => d.Day, d => d.ActualMinutes);
        var blank = 0;

        for (var i = 1; i <= WindowDays; i++)
        {
            var day = today.AddDays(-i);

            if (byDay.TryGetValue(day, out var minutes) && minutes > 0)
            {
                break;
            }

            blank++;
        }

        return blank;
    }

    /// <summary>
    /// 一周最多调一次：校准日按「周一」起算的一周归组。
    /// 从未校准过 → 第一次遇到就调；校准过 → 到了下一周（周一或之后第一次运行）才调。
    /// </summary>
    public static bool IsCalibrationDue(DateOnly today, DateOnly? lastCalibratedOn)
    {
        if (lastCalibratedOn is not { } last)
        {
            return true;
        }

        return WeekStart(today) > WeekStart(last);
    }

    /// <summary>离目标最多走 15%：低不破 85%，高不破 115%。</summary>
    public static int ClampStep(int current, int target)
    {
        if (current <= 0)
        {
            return Math.Max(1, target);
        }

        // 用"整数误差 + 四舍五入"算 15%：直接写 `floor(current * 1.15)` 会踩浮点
        // （360 × 1.15 = 413.99999… → floor 成 413，凭空少 1 分钟）。
        var delta = (int)Math.Round(current * MaxStepRatio, MidpointRounding.AwayFromZero);
        var low = current - delta;
        var high = current + delta;

        var clamped = Math.Clamp(target, Math.Max(1, low), Math.Max(1, high));
        return Math.Max(1, clamped);
    }

    /// <summary>这一次到底做什么。纯函数：同样的输入永远同样的结论。</summary>
    public static CapacityDecision Decide(CapacityInput input)
    {
        // 还没问过容量：先走首次询问，不凭空校准。
        if (input.CurrentMinutes <= 0)
        {
            return None(input, "还没问过容量");
        }

        // 固定，不自动调。
        if (input.Fixed)
        {
            return None(input, "固定不自动调");
        }

        var window = Window(input.Days, input.Today);
        var median = Median(window, out var sampleDays);
        var blank = TrailingBlankDays(window, input.Today);

        var manual = input.ManualMinutes is > 0 ? input.ManualMinutes : null;
        var anchorActive = manual is not null && input.ManualUntil is { } until && input.Today <= until;
        var anchorExpired = manual is not null && input.ManualUntil is { } u && input.Today > u;

        if (anchorActive)
        {
            return None(input, "手动值在期限内");
        }

        // 数据不够：不调。到期的手动锚点先留着，等数据够了再判。
        var dataOk = median is { } && sampleDays >= MinSampleDays && blank < TrailingBlankLimit;
        if (!dataOk)
        {
            return None(input, anchorExpired ? "手动值到期，但最近数据不够" : "最近数据不够");
        }

        var target = median!.Value;
        var next = ClampStep(input.CurrentMinutes, target);

        if (anchorExpired)
        {
            // 【和"实际"比，不和"封顶后的 next"比】15% 封顶是给自动调用的；
            // 到期询问问的是「你设的 6 小时，实际只做到 4 小时，要改吗？」——
            // 拿封顶后的 5.1 小时去比，永远差不到 25%，这句就永远问不出来。
            var diff = Math.Abs(target - manual!.Value);
            var ratio = diff / (double)Math.Max(1, manual.Value);

            if (diff >= AskMinDiffMinutes && ratio >= AskDiffRatio)
            {
                return new CapacityDecision(
                    CapacityOutcome.Ask,
                    input.CurrentMinutes,
                    ClearManualAnchor: false,
                    SetLastCalibrated: true,
                    AskOldMinutes: manual,
                    AskTargetMinutes: target,
                    Reason: $"手动值到期且差得多（{manual} → {target}）");
            }

            // 差得不多：恢复自动，按 15% 封顶应用。
            return new CapacityDecision(
                CapacityOutcome.Applied,
                next,
                ClearManualAnchor: true,
                SetLastCalibrated: true,
                Reason: $"手动值到期，恢复自动（{input.CurrentMinutes} → {next}）");
        }

        // 没有锚点：一周最多调一次。
        if (!IsCalibrationDue(input.Today, input.LastCalibratedOn))
        {
            return None(input, "这周已经校准过");
        }

        if (next == input.CurrentMinutes)
        {
            // 校准后没变：记下本周已校准，免得每天重算。
            return new CapacityDecision(
                CapacityOutcome.None,
                input.CurrentMinutes,
                ClearManualAnchor: false,
                SetLastCalibrated: true,
                Reason: "校准后没变");
        }

        return new CapacityDecision(
            CapacityOutcome.Applied,
            next,
            ClearManualAnchor: false,
            SetLastCalibrated: true,
            Reason: $"自动校准（{input.CurrentMinutes} → {next}，中位数 {target}）");
    }

    /// <summary>本周的周一（把一周从周一开始算）。</summary>
    public static DateOnly WeekStart(DateOnly day) =>
        day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    private static CapacityDecision None(CapacityInput input, string reason) =>
        new(CapacityOutcome.None, input.CurrentMinutes, ClearManualAnchor: false, SetLastCalibrated: false, Reason: reason);
}
