using System.Text.RegularExpressions;

namespace DayManager.Core.Modules.Chat;

/// <summary>批量确认卡里的单条待办/约定候选。</summary>
public sealed class FragmentDraftItem
{
    public bool Selected { get; set; } = true;
    public string Title { get; set; } = string.Empty;
    public string? DateText { get; set; }
    public string? TimeText { get; set; }
    public string SourceSnippet { get; set; } = string.Empty;
    public bool ConvertToPromise { get; set; }
}

/// <summary>
/// 多模态碎片捕获与意图区分纯规则（Phase 1 · WP3）：
/// - 发报错截图/代码异常问问题 → 不含日程/约定意图，按普通多模态回复，绝不硬弹确认卡；
/// - 发群通知/作业DDL/会议安排 → 识别出 1 条或多条可编辑批量确认卡项（支持取消勾选、微调、单条切转为约定）。
/// </summary>
public static class FragmentCaptureRules
{
    private static readonly string[] NonScheduleTechSignals =
    {
        "报错", "异常", "exception", "error", "stacktrace", "nullreference",
        "怎么修", "为什么报错", "编译失败", "语法错误", "bug", "调试"
    };

    private static readonly string[] ScheduleOrPromiseSignals =
    {
        "截止", "ddl", "提交", "交作业", "作业", "实验报告", "开会", "会议",
        "面试", "考试", "答辩", "提醒我", "别忘了", "周前", "号前", "点前",
        "明天", "后天", "下周", "通知", "群通知"
    };

    private static readonly Regex DateRegex = new(@"(\d{4}-\d{1,2}-\d{1,2}|\d{1,2}月\d{1,2}[日号]|\d{1,2}/\d{1,2})", RegexOptions.Compiled);
    private static readonly Regex TimeRegex = new(@"(\d{1,2}:\d{2}|\d{1,2}点半?)", RegexOptions.Compiled);

    /// <summary>判断一段文本（或图片解析文本）是否包含日程/约定捕获意图。</summary>
    public static bool HasScheduleOrPromiseIntent(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var lower = text.Trim().ToLowerInvariant();
        var hasScheduleSignal = ScheduleOrPromiseSignals.Any(s => lower.Contains(s, StringComparison.OrdinalIgnoreCase));
        if (!hasScheduleSignal)
        {
            return false;
        }

        // 若主要是报错提问且没有任何日期/时间/明确 DDL 词，不弹确认卡
        var isTechErrorQuestion = NonScheduleTechSignals.Any(s => lower.Contains(s, StringComparison.OrdinalIgnoreCase));
        if (isTechErrorQuestion && !DateRegex.IsMatch(text) && !lower.Contains("截止") && !lower.Contains("ddl") && !lower.Contains("交作业"))
        {
            return false;
        }

        return true;
    }

    /// <summary>从群通知 / 多行碎片文本中提取可编辑的批量确认卡草稿列表。</summary>
    public static List<FragmentDraftItem> ExtractDrafts(string? rawText)
    {
        if (!HasScheduleOrPromiseIntent(rawText))
        {
            return new List<FragmentDraftItem>();
        }

        var lines = rawText!
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var drafts = new List<FragmentDraftItem>();
        foreach (var line in lines)
        {
            var clean = line.TrimStart('-', '•', '·', '*', ' ', '1', '2', '3', '4', '5', '6', '7', '8', '9', '0', '.', '、', ')');
            if (clean.Length < 3)
            {
                continue;
            }

            if (ScheduleOrPromiseSignals.Any(s => clean.Contains(s, StringComparison.OrdinalIgnoreCase))
                || DateRegex.IsMatch(clean)
                || TimeRegex.IsMatch(clean))
            {
                var dateMatch = DateRegex.Match(clean);
                var timeMatch = TimeRegex.Match(clean);
                var isPromise = clean.Contains("提醒我", StringComparison.OrdinalIgnoreCase)
                    || clean.Contains("每天", StringComparison.OrdinalIgnoreCase);

                var title = clean.Length > 36 ? clean[..36] + "…" : clean;
                drafts.Add(new FragmentDraftItem
                {
                    Selected = true,
                    Title = title,
                    DateText = dateMatch.Success ? dateMatch.Value : null,
                    TimeText = timeMatch.Success ? timeMatch.Value : null,
                    SourceSnippet = line,
                    ConvertToPromise = isPromise
                });
            }
        }

        if (drafts.Count == 0)
        {
            var trimmed = rawText!.Trim();
            drafts.Add(new FragmentDraftItem
            {
                Selected = true,
                Title = trimmed.Length > 36 ? trimmed[..36] + "…" : trimmed,
                DateText = DateRegex.Match(trimmed) is { Success: true } dm ? dm.Value : null,
                TimeText = TimeRegex.Match(trimmed) is { Success: true } tm ? tm.Value : null,
                SourceSnippet = trimmed
            });
        }

        return drafts;
    }
}
