using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Memory;

/// <summary>每日/定时生命周期巡检对单条记忆的处置动作。</summary>
public enum MemoryTickAction
{
    Keep = 0,
    ExpireToDelete = 1,
    ExpireToNeedsConfirm = 2
}

/// <summary>
/// 记忆三分类与四档生命周期纯规则（Phase 1 · WP1）。
/// 界面、仓储、AI 提示词与定时清理共用同一套口径。
/// </summary>
public static class MemoryLifecycleRules
{
    /// <summary>短期记忆无明确事件日时的默认未提及兜底天数。</summary>
    public const int ShortTermFallbackDays = 7;

    /// <summary>连续被否掉多少次后自动转为待确认并停止主动约束。</summary>
    public const int RejectThreshold = 2;

    /// <summary>三分类固定展示顺序：偏好 → 规矩 → 近况。</summary>
    public static readonly MemoryCategory[] CategoryDisplayOrder =
    {
        MemoryCategory.Preference,
        MemoryCategory.Rule,
        MemoryCategory.Recent
    };

    public static string Label(this MemoryCategory category) => category switch
    {
        MemoryCategory.Rule => "规矩",
        MemoryCategory.Recent => "近况",
        _ => "偏好"
    };

    public static string ToKey(this MemoryCategory category) => category switch
    {
        MemoryCategory.Rule => "rule",
        MemoryCategory.Recent => "recent",
        _ => "preference"
    };

    public static MemoryCategory? ParseCategory(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "preference" or "pref" or "偏好" or "you" => MemoryCategory.Preference,
            "rule" or "规矩" or "规则" or "we" => MemoryCategory.Rule,
            "recent" or "近况" or "短期" => MemoryCategory.Recent,
            _ => null
        };
    }

    public static string Label(this MemoryLifecycle lifecycle) => lifecycle switch
    {
        MemoryLifecycle.Phase => "阶段",
        MemoryLifecycle.ShortTerm => "短期",
        MemoryLifecycle.NeedsConfirm => "待确认",
        _ => "常驻"
    };

    public static string ToKey(this MemoryLifecycle lifecycle) => lifecycle switch
    {
        MemoryLifecycle.Phase => "phase",
        MemoryLifecycle.ShortTerm => "short_term",
        MemoryLifecycle.NeedsConfirm => "needs_confirm",
        _ => "permanent"
    };

    public static MemoryLifecycle? ParseLifecycle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "permanent" or "常驻" or "长期" => MemoryLifecycle.Permanent,
            "phase" or "阶段" => MemoryLifecycle.Phase,
            "short_term" or "shortterm" or "short" or "短期" => MemoryLifecycle.ShortTerm,
            "needs_confirm" or "needsconfirm" or "待确认" => MemoryLifecycle.NeedsConfirm,
            _ => null
        };
    }

    /// <summary>各分类的默认生命周期：偏好/规矩默认常驻，近况默认短期。</summary>
    public static MemoryLifecycle DefaultLifecycleFor(MemoryCategory category) => category switch
    {
        MemoryCategory.Recent => MemoryLifecycle.ShortTerm,
        _ => MemoryLifecycle.Permanent
    };

    /// <summary>
    /// 计算短期记忆的到期时刻：
    /// ① 有明确事件日 → 事件日 + 1 天 23:59:59（本地时区）；
    /// ② 无事件日 → 最近提及时刻（或创建时刻）+ 7 天。
    /// </summary>
    public static DateTimeOffset ComputeShortTermExpiry(
        DateOnly? eventDay,
        DateTimeOffset createdAt,
        DateTimeOffset? lastMentionedAt = null)
    {
        if (eventDay is { } d)
        {
            var endDay = d.AddDays(1);
            var local = endDay.ToDateTime(new TimeOnly(23, 59, 59));
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

        var anchor = lastMentionedAt ?? createdAt;
        return anchor.AddDays(ShortTermFallbackDays);
    }

    /// <summary>评估某条记忆在 now 时刻的生命周期处置动作。</summary>
    public static MemoryTickAction EvaluateLifecycle(AiMemory memory, DateTimeOffset now)
    {
        if (memory.DeletedAt != null)
        {
            return MemoryTickAction.Keep;
        }

        switch (memory.Lifecycle)
        {
            case MemoryLifecycle.ShortTerm:
            {
                if (memory.ExpiresAt is { } exp)
                {
                    return now >= exp ? MemoryTickAction.ExpireToDelete : MemoryTickAction.Keep;
                }

                var anchor = memory.LastMentionedAt ?? memory.CreatedAt;
                if (anchor != default && now >= anchor.AddDays(ShortTermFallbackDays))
                {
                    return MemoryTickAction.ExpireToDelete;
                }

                return MemoryTickAction.Keep;
            }

            case MemoryLifecycle.Phase:
            {
                if (memory.ExpiresAt is { } exp && now >= exp)
                {
                    return MemoryTickAction.ExpireToNeedsConfirm;
                }

                return MemoryTickAction.Keep;
            }

            default:
                return MemoryTickAction.Keep;
        }
    }

    /// <summary>
    /// 该记忆是否可作为主动约束（日程建议 / 提醒过滤 / 摘要）：
    /// 待确认条目立刻停止主动约束行为。
    /// </summary>
    public static bool IsActiveConstraint(AiMemory memory) =>
        memory.DeletedAt == null && memory.Lifecycle != MemoryLifecycle.NeedsConfirm;

    /// <summary>
    /// 记录一次用户在日程建议或提醒中否掉该记忆：
    /// 连续否掉 2 次自动转为待确认，返回 true 表示本次触发了降级。
    /// </summary>
    public static bool RecordRejection(AiMemory memory)
    {
        memory.RejectCount++;
        if (memory.RejectCount >= RejectThreshold && memory.Lifecycle != MemoryLifecycle.NeedsConfirm)
        {
            memory.Lifecycle = MemoryLifecycle.NeedsConfirm;
            return true;
        }

        return false;
    }

    /// <summary>每日整理是否允许自动改写该条目（用户手动编辑过的绝不改写）。</summary>
    public static bool CanAutoDistillOverwrite(AiMemory memory) => !memory.UserEdited;

    /// <summary>
    /// 检测同类短期近况是否高频重复：
    /// 若已有至少 1 条未删的短期/近况记忆与新内容高度相似（复用 MemoryExclusion 归一化与重合度），
    /// 返回 true（提议转为待确认，等待用户决定是否晋升为常驻规矩/偏好）。
    /// </summary>
    public static bool ShouldProposePromotion(IReadOnlyList<AiMemory> existing, string content, Guid? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var candidates = existing
            .Where(m => m.DeletedAt == null
                        && m.Id != excludeId
                        && (m.Lifecycle == MemoryLifecycle.ShortTerm || m.Category == MemoryCategory.Recent)
                        && !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => m.Content)
            .ToList();

        return candidates.Count > 0 && MemoryExclusion.Matches(content, candidates);
    }
}
