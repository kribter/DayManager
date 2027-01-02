using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.Core.Modules.Sync;

/// <summary>已登记的同步设备信息。</summary>
public sealed record SyncDeviceInfo(
    string DeviceId,
    string DeviceName,
    string Platform, // "Windows" | "Android"
    DateTimeOffset LastSeenAtUtc);

/// <summary>
/// 脱敏时间区间同步 DTO（P3-2 隐私红线：物理不包含任何窗口标题字段，兼容未来 Android UsageStatsManager 批量上报）。
/// </summary>
public sealed record SyncUsageIntervalDto(
    Guid Id,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string DeviceId,
    string AppName,
    AppKind AppKind);

/// <summary>
/// 同步约定 DTO（预留 NextTriggerAtUtc 与 Urgency，供未来 Android 写入本地 AlarmManager）。
/// </summary>
public sealed record SyncPromiseDto(
    Guid Id,
    string Content,
    PromiseStatus Status,
    PromiseUrgency Urgency,
    DateTimeOffset? NextTriggerAtUtc,
    bool IsRecurring,
    bool IsSilenced,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt);

/// <summary>计时会话同步 DTO（用于跨端单活跃会话冲突裁决）。</summary>
public sealed record SyncTimerSessionDto(
    Guid ItemId,
    string DeviceId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EndedAtUtc,
    bool IsActive);

public sealed record SyncPullRequest(
    DateTimeOffset? SinceUtc,
    string DeviceId);

public sealed record SyncPullResponse(
    DateTimeOffset ServerCursorUtc,
    List<Item> Items,
    List<AiMemory> Memories,
    List<SyncPromiseDto> Promises,
    List<Achievement> Achievements,
    List<ChatMessage> Chats,
    List<SyncUsageIntervalDto> UsageIntervals,
    List<SyncDeviceInfo> Devices,
    List<Project>? Projects = null);

public sealed record SyncPushRequest(
    string DeviceId,
    List<Item>? Items = null,
    List<AiMemory>? Memories = null,
    List<Promise>? Promises = null,
    List<Achievement>? Achievements = null,
    List<ChatMessage>? Chats = null,
    List<SyncTimerSessionDto>? TimerSessions = null,
    List<SyncUsageIntervalDto>? UsageIntervals = null,
    List<Project>? Projects = null);

public sealed record SyncPushResponse(
    bool Ok,
    DateTimeOffset ServerCursorUtc,
    int MergedCount,
    List<string> ConflictNotices,
    TimerConflictResolution? TimerResolution = null);

/// <summary>
/// 增量同步合并纯规则（Phase 3 · P3-1 / P3-3）：
/// - GUID 主键 + UTC UpdatedAt（Last-Write-Wins）+ DeletedAt 软删除墓碑优先（已删条目绝不复生）；
/// - cloud vs local 扩展按宿主运行模式清晰分流。
/// </summary>
public static class SyncMergeRules
{
    public static bool ShouldAcceptIncoming(
        DateTimeOffset localUpdatedAtUtc,
        DateTimeOffset? localDeletedAtUtc,
        DateTimeOffset incomingUpdatedAtUtc,
        DateTimeOffset? incomingDeletedAtUtc)
    {
        // 墓碑优先：本地已删 → 拒绝非删除写回（绝不复生）
        if (localDeletedAtUtc is not null && incomingDeletedAtUtc is null)
        {
            return false;
        }

        // 远端是软删除墓碑 → 只要本地没删，一律接受删除
        if (incomingDeletedAtUtc is not null && localDeletedAtUtc is null)
        {
            return true;
        }

        // 同为存活或同为墓碑 → UTC UpdatedAt Last-Write-Wins
        return incomingUpdatedAtUtc >= localUpdatedAtUtc;
    }

    /// <summary>P3-3：cloud 扩展仅在云端运行，local 扩展仅在桌面本机运行，不重复触发。</summary>
    public static bool ShouldExecutePluginOnHost(string? runLocation, bool isCloudServer)
    {
        var isCloudPlugin = string.Equals(runLocation?.Trim(), "cloud", StringComparison.OrdinalIgnoreCase);
        return isCloudServer ? isCloudPlugin : !isCloudPlugin;
    }

    /// <summary>共享 LWW 字段合并函数（Api 与 App 共用一处，杜绝双份实现字段漂移）。</summary>
    public static void ApplyItemFields(Item target, Item incoming, string? deviceId = null)
    {
        target.Title = incoming.Title;
        target.Notes = incoming.Notes;
        target.Status = incoming.Status;
        target.StartAt = incoming.StartAt;
        target.EndAt = incoming.EndAt;
        target.DueAt = incoming.DueAt;
        target.TimePeriod = incoming.TimePeriod;
        target.EstimateMinutes = incoming.EstimateMinutes;
        target.DurationMinutes = incoming.DurationMinutes;
        target.ActualMinutes = Math.Max(target.ActualMinutes ?? 0, incoming.ActualMinutes ?? 0);
        target.MinimalStep = incoming.MinimalStep;
        target.Priority = incoming.Priority;
        target.RRule = incoming.RRule;
        target.ExDates = incoming.ExDates;
        target.ProjectId = incoming.ProjectId;
        target.DeletedAt = incoming.DeletedAt;
        target.UpdatedAt = incoming.UpdatedAt;
        if (deviceId is not null)
        {
            target.DeviceId = deviceId;
        }
    }

    public static void ApplyMemoryFields(AiMemory target, AiMemory incoming, string? deviceId = null)
    {
        target.Content = incoming.Content;
        target.Reason = incoming.Reason;
        target.Category = incoming.Category;
        target.Lifecycle = incoming.Lifecycle;
        target.ExpiresAt = incoming.ExpiresAt;
        target.UserEdited = incoming.UserEdited;
        target.DeletedAt = incoming.DeletedAt;
        target.UpdatedAt = incoming.UpdatedAt;
        if (deviceId is not null)
        {
            target.DeviceId = deviceId;
        }
    }

    public static void ApplyProjectFields(Project target, Project incoming)
    {
        target.Name = incoming.Name;
        target.Description = incoming.Description;
        target.Color = incoming.Color;
        target.TargetDate = incoming.TargetDate;
        target.Status = incoming.Status;
        target.GoalMilestonesJson = incoming.GoalMilestonesJson;
        target.GoalWalkedJson = incoming.GoalWalkedJson;
        target.GoalNextStepJson = incoming.GoalNextStepJson;
        target.GoalNextStepItemId = incoming.GoalNextStepItemId;
        target.DeletedAt = incoming.DeletedAt;
        target.UpdatedAt = incoming.UpdatedAt;
    }
}
