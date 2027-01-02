using System.Globalization;
using System.Text.RegularExpressions;
using DayManager.Core.Entities;
using DayManager.Core.Modules.Memory;

namespace DayManager.Core.Modules.Schedule;

/// <summary>一般作息的来源。</summary>
public enum RoutineSourceKind
{
    Default = 0,
    ManualSetting = 1,
    Memory = 2,
    RecentUsage = 3
}

/// <summary>解析后的「一般作息」结果（含起止时间、各自来源与人话说明）。</summary>
public sealed record ResolvedRoutine(
    TimeOnly WorkStart,
    TimeOnly WorkEnd,
    RoutineSourceKind StartSource,
    RoutineSourceKind EndSource,
    string SummaryText,
    Guid? SourceMemoryId = null);

/// <summary>近 N 天单个自然夜（归属到「睡前那天」）的活跃边界样本。</summary>
public sealed record NightActivitySample(
    DateOnly NightDay,
    DateTimeOffset? FirstMorningActiveLocal,
    DateTimeOffset? LastNightActiveLocal);

/// <summary>
/// 「一般作息」统一判定与推断规则（Core 纯规则）：
/// 优先级：手动指定 &gt; 有效记忆 &gt; 近 7 天活跃记录中位数（≥3 天）&gt; 默认（08:00–23:00）。
/// 统一处理跨午夜（00:00–03:59 归属到前一晚），避免 00:30 被误判成早于 23:00。
/// </summary>
public static partial class RestRoutineRules
{
    public const string AutoPolicyValue = "auto";
    public static readonly TimeOnly DefaultWorkStart = new(8, 0);
    public static readonly TimeOnly DefaultWorkEnd = new(23, 0);

    /// <summary>作息日界分水岭：04:00 之前算前一晚的延续。</summary>
    public const int RoutineDayPivotHour = 4;

    /// <summary>活跃记录推断至少需要的有效天数样本。</summary>
    public const int MinUsageSampleDays = 3;

    private static readonly string[] SleepExcludeKeywords =
        ["午睡", "睡午觉", "睡了", "睡够", "睡醒", "睡不着"];

    private static readonly string[] BedtimeReminderKeywords =
        ["睡觉", "准备睡", "该睡", "早睡", "早点睡", "入睡", "就寝", "熄灯"];

    [GeneratedRegex(
        @"(?:平时|一般|通常|习惯|每天|晚上|夜里|半夜|凌晨)?\s*(?<h>\d{1,2}|十二|十一|零|一|二|两|九|十)\s*(?:[:：点时]\s*(?<m>\d{1,2}|半)?)?\s*(?:分)?\s*(?:左右|前|之前|以后|后)?\s*(?:睡觉|入睡|就寝|上床|睡|休息)",
        RegexOptions.Compiled)]
    private static partial Regex BedtimeMemoryRegex();

    [GeneratedRegex(
        @"(?:平时|一般|通常|习惯|每天|早上|早晨|上午)?\s*(?<h>\d{1,2}|十一|五|六|七|八|九|十)\s*(?:[:：点时]\s*(?<m>\d{1,2}|半)?)?\s*(?:分)?\s*(?:左右|前|之前)?\s*(?:起床|早起|醒|开始学习|开始干活)",
        RegexOptions.Compiled)]
    private static partial Regex WakeupMemoryRegex();

    /// <summary>把时刻映射到作息分钟轴（04:00=240 .. 23:59=1439, 00:00=1440 .. 03:59=1679）。</summary>
    public static int ToRoutineMinutes(TimeOnly time) =>
        time.Hour < RoutineDayPivotHour
            ? (24 + time.Hour) * 60 + time.Minute
            : time.Hour * 60 + time.Minute;

    /// <summary>把本地起止时刻的结束点映射到作息分钟轴（跨日或凌晨归属前一晚）。</summary>
    public static int ToRoutineMinutes(DateTime startLocal, DateTime endLocal) =>
        startLocal.Hour < RoutineDayPivotHour || endLocal.Date > startLocal.Date
            ? (24 + endLocal.Hour) * 60 + endLocal.Minute
            : endLocal.Hour * 60 + endLocal.Minute;

    /// <summary>判断当前时刻是否落在 [workStart, workEnd] 内（支持 workEnd 跨午夜）。</summary>
    public static bool IsWithinWorkHours(TimeOnly now, TimeOnly workStart, TimeOnly workEnd) =>
        workStart <= workEnd
            ? now >= workStart && now <= workEnd
            : now >= workStart || now <= workEnd;

    /// <summary>识别「提醒准备睡觉 / 该睡了 / 熄灯」等本身就应在睡前触发的标题。</summary>
    public static bool IsSleepOrRestReminderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        foreach (var kw in BedtimeReminderKeywords)
        {
            if (title.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>从有效记忆中推断入睡/作息结束时间；返回命中记忆便于关联 [记错了]。</summary>
    public static (TimeOnly Time, AiMemory Memory)? TryInferWorkEndFromMemories(IReadOnlyList<AiMemory>? memories)
    {
        if (memories is null || memories.Count == 0)
        {
            return null;
        }

        foreach (var mem in memories)
        {
            if (!MemoryLifecycleRules.IsActiveConstraint(mem) || string.IsNullOrWhiteSpace(mem.Content))
            {
                continue;
            }

            var content = mem.Content;
            if (ContainsAny(content, SleepExcludeKeywords))
            {
                continue;
            }

            var match = BedtimeMemoryRegex().Match(content);
            if (!match.Success)
            {
                continue;
            }

            var rawHour = ParseHourToken(match.Groups["h"].Value);
            if (rawHour is null)
            {
                continue;
            }

            var hour = rawHour.Value switch
            {
                0 or 12 or 24 => 0,
                >= 1 and <= 3 => rawHour.Value,
                >= 9 and <= 11 => rawHour.Value + 12,
                >= 21 and <= 23 => rawHour.Value,
                _ => -1
            };
            if (hour < 0)
            {
                continue;
            }

            var minute = ParseMinuteToken(match.Groups["m"].Value);
            if (minute is null)
            {
                continue;
            }

            return (new TimeOnly(hour, minute.Value), mem);
        }

        return null;
    }

    /// <summary>从有效记忆中推断起床/作息开始时间。</summary>
    public static (TimeOnly Time, AiMemory Memory)? TryInferWorkStartFromMemories(IReadOnlyList<AiMemory>? memories)
    {
        if (memories is null || memories.Count == 0)
        {
            return null;
        }

        foreach (var mem in memories)
        {
            if (!MemoryLifecycleRules.IsActiveConstraint(mem) || string.IsNullOrWhiteSpace(mem.Content))
            {
                continue;
            }

            var content = mem.Content;
            var match = WakeupMemoryRegex().Match(content);
            if (!match.Success)
            {
                continue;
            }

            // 排除「想起」「一起」等误匹配
            if (match.Value.Contains("想起", StringComparison.Ordinal) || match.Value.Contains("一起", StringComparison.Ordinal))
            {
                continue;
            }

            var rawHour = ParseHourToken(match.Groups["h"].Value);
            if (rawHour is null || rawHour.Value is < 5 or > 11)
            {
                continue;
            }

            var minute = ParseMinuteToken(match.Groups["m"].Value);
            if (minute is null)
            {
                continue;
            }

            return (new TimeOnly(rawHour.Value, minute.Value), mem);
        }

        return null;
    }

    /// <summary>从近 N 天晚间活跃边界推断作息结束时间（中位数、15 分钟取整、钳制 21:30–02:30）。</summary>
    public static TimeOnly? TryInferWorkEndFromUsage(IReadOnlyList<NightActivitySample>? samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return null;
        }

        var mins = new List<int>();
        foreach (var s in samples)
        {
            if (s.LastNightActiveLocal is not { } last)
            {
                continue;
            }

            var t = TimeOnly.FromDateTime(last.ToLocalTime().DateTime);
            var m = ToRoutineMinutes(t);
            // 仅采纳 [20:30, 23:59] 或 [00:00, 03:59]
            if (m is >= 1230 and <= 1679)
            {
                mins.Add(m);
            }
        }

        if (mins.Count < MinUsageSampleDays)
        {
            return null;
        }

        var median = ComputeMedian(mins);
        var rounded = (int)(Math.Round(median / 15.0) * 15);
        var clamped = Math.Clamp(rounded, 21 * 60 + 30, 26 * 60 + 30);
        var mod = clamped % (24 * 60);
        return new TimeOnly(mod / 60, mod % 60);
    }

    /// <summary>从近 N 天早晨首次活跃边界推断作息开始时间（中位数、15 分钟取整、钳制 06:00–11:30）。</summary>
    public static TimeOnly? TryInferWorkStartFromUsage(IReadOnlyList<NightActivitySample>? samples)
    {
        if (samples is null || samples.Count == 0)
        {
            return null;
        }

        var mins = new List<int>();
        foreach (var s in samples)
        {
            if (s.FirstMorningActiveLocal is not { } first)
            {
                continue;
            }

            var t = TimeOnly.FromDateTime(first.ToLocalTime().DateTime);
            var m = t.Hour * 60 + t.Minute;
            // 仅采纳 [05:00, 12:30]
            if (m is >= 300 and <= 750)
            {
                mins.Add(m);
            }
        }

        if (mins.Count < MinUsageSampleDays)
        {
            return null;
        }

        var median = ComputeMedian(mins);
        var rounded = (int)(Math.Round(median / 15.0) * 15);
        var clamped = Math.Clamp(rounded, 6 * 60, 11 * 60 + 30);
        return new TimeOnly(clamped / 60, clamped % 60);
    }

    /// <summary>解析最终生效的「一般作息」起止时刻、来源与摘要文案。</summary>
    public static ResolvedRoutine Resolve(
        string? rawWorkStart,
        string? rawWorkEnd,
        IReadOnlyList<AiMemory>? memories = null,
        IReadOnlyList<NightActivitySample>? recentSamples = null)
    {
        var (start, startSrc, _) = ResolveBound(
            rawWorkStart,
            isStart: true,
            memories,
            recentSamples);

        var (end, endSrc, endMem) = ResolveBound(
            rawWorkEnd,
            isStart: false,
            memories,
            recentSamples);

        var reasonText = FormatSourceSummary(startSrc, endSrc, endMem);
        var summary = $"当前生效：{start:HH:mm} – {end:HH:mm}（{reasonText}）";
        return new ResolvedRoutine(start, end, startSrc, endSrc, summary, endMem?.Id);
    }

    public static bool IsAutoOrUnset(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), AutoPolicyValue, StringComparison.OrdinalIgnoreCase);

    private static (TimeOnly Time, RoutineSourceKind Source, AiMemory? SourceMemory) ResolveBound(
        string? raw,
        bool isStart,
        IReadOnlyList<AiMemory>? memories,
        IReadOnlyList<NightActivitySample>? recentSamples)
    {
        if (!IsAutoOrUnset(raw)
            && TimeOnly.TryParseExact(raw!.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var manual))
        {
            return (manual, RoutineSourceKind.ManualSetting, null);
        }

        if (isStart)
        {
            if (TryInferWorkStartFromMemories(memories) is { } startMem)
            {
                return (startMem.Time, RoutineSourceKind.Memory, startMem.Memory);
            }

            if (TryInferWorkStartFromUsage(recentSamples) is { } startUsage)
            {
                return (startUsage, RoutineSourceKind.RecentUsage, null);
            }

            return (DefaultWorkStart, RoutineSourceKind.Default, null);
        }

        if (TryInferWorkEndFromMemories(memories) is { } endMem)
        {
            return (endMem.Time, RoutineSourceKind.Memory, endMem.Memory);
        }

        if (TryInferWorkEndFromUsage(recentSamples) is { } endUsage)
        {
            return (endUsage, RoutineSourceKind.RecentUsage, null);
        }

        return (DefaultWorkEnd, RoutineSourceKind.Default, null);
    }

    private static string FormatSourceSummary(RoutineSourceKind startSrc, RoutineSourceKind endSrc, AiMemory? endMem)
    {
        if (startSrc == RoutineSourceKind.ManualSetting && endSrc == RoutineSourceKind.ManualSetting)
        {
            return "手动指定";
        }

        if (endSrc == RoutineSourceKind.Memory && endMem is not null)
        {
            var snippet = endMem.Content.Length > 18 ? endMem.Content[..18] + "…" : endMem.Content;
            return $"自动推断 · 依据记忆「{snippet}」";
        }

        if (endSrc == RoutineSourceKind.RecentUsage || startSrc == RoutineSourceKind.RecentUsage)
        {
            return "自动推断 · 依据近 7 天活跃记录";
        }

        if (startSrc == RoutineSourceKind.Memory)
        {
            return "自动推断 · 依据有效记忆";
        }

        if (startSrc == RoutineSourceKind.ManualSetting || endSrc == RoutineSourceKind.ManualSetting)
        {
            return "部分手动指定，其余暂按默认";
        }

        return "自动推断 · 记录不足 3 天，暂按默认";
    }

    private static bool ContainsAny(string text, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int? ParseHourToken(string token) => token switch
    {
        "零" => 0,
        "一" => 1,
        "二" or "两" => 2,
        "五" => 5,
        "六" => 6,
        "七" => 7,
        "八" => 8,
        "九" => 9,
        "十" => 10,
        "十一" => 11,
        "十二" => 12,
        _ when int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 24 => n,
        _ => null
    };

    private static int? ParseMinuteToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return 0;
        }

        if (token == "半")
        {
            return 30;
        }

        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) && m is >= 0 and <= 59)
        {
            return m;
        }

        return null;
    }

    private static double ComputeMedian(List<int> values)
    {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) / 2.0;
    }
}
