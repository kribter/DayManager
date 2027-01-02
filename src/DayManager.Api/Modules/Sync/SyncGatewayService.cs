using System.Text.Json;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Sync;
using DayManager.Data;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Modules.Sync;

/// <summary>
/// Phase 3 · P3-1 / P3-2 多用户增量同步网关：
/// - 严格按 UserContext.CurrentUserId 隔离；
/// - GUID + UTC UpdatedAt (LWW) + DeletedAt 墓碑优先（绝不复生）；
/// - 离线双端计时撞车按最新 StartedAt 胜出并自动封口结算旧会话（不丢时长）；
/// - 时间区间同步物理不含窗口标题（严禁窗口标题上云）。
/// </summary>
public sealed class SyncGatewayService
{
    private const string DevicesKeyPrefix = "sync.devices.";

    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly PolicyRepository _policy;

    public SyncGatewayService(IDbContextFactory<AppDbContext> factory, PolicyRepository policy)
    {
        _factory = factory;
        _policy = policy;
    }

    private static string DeviceKey(Guid? uid) =>
        DevicesKeyPrefix + (uid?.ToString("N") ?? "local_default");

    public async Task<List<SyncDeviceInfo>> GetDevicesAsync(CancellationToken ct = default)
    {
        var raw = await _policy.GetRawAsync(DeviceKey(UserContext.CurrentUserId), ct);
        if (string.IsNullOrWhiteSpace(raw)) return new List<SyncDeviceInfo>();
        try
        {
            return JsonSerializer.Deserialize<List<SyncDeviceInfo>>(raw) ?? new List<SyncDeviceInfo>();
        }
        catch
        {
            return new List<SyncDeviceInfo>();
        }
    }

    public async Task<List<SyncDeviceInfo>> RegisterDeviceAsync(
        string deviceId,
        string deviceName,
        string platform,
        CancellationToken ct = default)
    {
        var list = await GetDevicesAsync(ct);
        var cleanId = string.IsNullOrWhiteSpace(deviceId) ? Guid.NewGuid().ToString("N") : deviceId.Trim();
        var cleanName = string.IsNullOrWhiteSpace(deviceName) ? cleanId : deviceName.Trim();
        var cleanPlat = string.Equals(platform, "Android", StringComparison.OrdinalIgnoreCase) ? "Android" : "Windows";

        list.RemoveAll(d => string.Equals(d.DeviceId, cleanId, StringComparison.OrdinalIgnoreCase));
        list.Add(new SyncDeviceInfo(cleanId, cleanName, cleanPlat, DateTimeOffset.UtcNow));

        await _policy.SetAsync(DeviceKey(UserContext.CurrentUserId), JsonSerializer.Serialize(list), PolicySource.System, "登记同步设备", ct);
        return list;
    }

    public async Task<SyncPullResponse> PullAsync(SyncPullRequest req, CancellationToken ct = default)
    {
        var uid = UserContext.CurrentUserId;
        var since = req.SinceUtc ?? DateTimeOffset.MinValue;
        var cursor = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(req.DeviceId))
        {
            var existing = await GetDevicesAsync(ct);
            var hit = existing.FirstOrDefault(d => string.Equals(d.DeviceId, req.DeviceId, StringComparison.OrdinalIgnoreCase));
            await RegisterDeviceAsync(req.DeviceId, hit?.DeviceName ?? req.DeviceId, hit?.Platform ?? "Windows", ct);
        }

        await using var db = await _factory.CreateDbContextAsync(ct);

        // IgnoreQueryFilters 以拉取 DeletedAt 软删除墓碑，同时手动严格按 UserId 隔离！
        var items = await db.Items.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var memories = await db.AiMemories.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var rawPromises = await db.Promises.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var promises = rawPromises.Select(p => new SyncPromiseDto(
            p.Id, p.Content, p.Status, p.Urgency, p.DueAt?.ToUniversalTime(), p.IsRecurring, p.IsSilenced, p.UpdatedAt, p.DeletedAt)).ToList();

        var achievements = await db.Achievements.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var chats = await db.ChatMessages.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var rawUsage = await db.UsageSessions.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        var projects = await db.Projects.IgnoreQueryFilters()
            .Where(x => (uid == null || x.UserId == uid) && x.UpdatedAt > since)
            .ToListAsync(ct);

        // 严守隐私红线：脱敏同步 DTO 物理不含窗口标题
        var usageIntervals = rawUsage.Select(u => new SyncUsageIntervalDto(
            u.Id,
            u.StartAt.ToUniversalTime(),
            u.EndAt.ToUniversalTime(),
            string.IsNullOrWhiteSpace(u.DeviceId) ? "local" : u.DeviceId,
            u.AppName ?? u.AppId ?? string.Empty,
            u.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral)).ToList();

        var devices = await GetDevicesAsync(ct);
        return new SyncPullResponse(cursor, items, memories, promises, achievements, chats, usageIntervals, devices, projects);
    }

    public async Task<SyncPushResponse> PushAsync(SyncPushRequest req, CancellationToken ct = default)
    {
        var uid = UserContext.CurrentUserId;
        var merged = 0;
        var notices = new List<string>();

        await using var db = await _factory.CreateDbContextAsync(ct);

        // 1) Items 增量合并（GUID + UTC UpdatedAt LWW + DeletedAt 墓碑优先）
        if (req.Items is { Count: > 0 })
        {
            foreach (var incoming in req.Items)
            {
                var local = await db.Items.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Id == incoming.Id, ct);

                if (local is not null && uid is not null && local.UserId != uid)
                {
                    notices.Add($"忽略跨账号冲突条目 {incoming.Id}");
                    continue;
                }

                if (local is null)
                {
                    incoming.UserId = uid;
                    incoming.DeviceId = req.DeviceId;
                    db.Items.Add(incoming);
                    merged++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, incoming.UpdatedAt, incoming.DeletedAt))
                {
                    SyncMergeRules.ApplyItemFields(local, incoming, req.DeviceId);
                    merged++;
                }
            }
        }

        // 2) Memories 增量合并
        if (req.Memories is { Count: > 0 })
        {
            foreach (var incoming in req.Memories)
            {
                var local = await db.AiMemories.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(x => x.Id == incoming.Id, ct);
                if (local is not null && uid is not null && local.UserId != uid)
                {
                    continue;
                }

                if (local is null)
                {
                    incoming.UserId = uid;
                    incoming.DeviceId = req.DeviceId;
                    db.AiMemories.Add(incoming);
                    merged++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, incoming.UpdatedAt, incoming.DeletedAt))
                {
                    SyncMergeRules.ApplyMemoryFields(local, incoming, req.DeviceId);
                    merged++;
                }
            }
        }

        // 2.5) Promises / Achievements / Chats 增量合并
        if (req.Promises is { Count: > 0 })
        {
            foreach (var p in req.Promises)
            {
                var local = await db.Promises.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == p.Id, ct);
                if (local is not null && uid is not null && local.UserId != uid)
                {
                    continue;
                }

                if (local is null)
                {
                    p.UserId = uid;
                    db.Promises.Add(p);
                    merged++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, p.UpdatedAt, p.DeletedAt))
                {
                    local.Content = p.Content;
                    local.Status = p.Status;
                    local.TriggerRule = p.TriggerRule;
                    local.ActionRule = p.ActionRule;
                    local.BoundaryRule = p.BoundaryRule;
                    local.Urgency = p.Urgency;
                    local.IsSilenced = p.IsSilenced;
                    local.DueAt = p.DueAt;
                    local.IsRecurring = p.IsRecurring;
                    local.ScheduleExpr = p.ScheduleExpr;
                    local.UpdatedAt = p.UpdatedAt;
                    local.DeletedAt = p.DeletedAt;
                    merged++;
                }
            }
        }

        if (req.Achievements is { Count: > 0 })
        {
            foreach (var a in req.Achievements)
            {
                var exists = await db.Achievements.IgnoreQueryFilters().AnyAsync(x => x.Id == a.Id, ct);
                if (exists) continue;
                a.UserId = uid;
                db.Achievements.Add(a);
                merged++;
            }
        }

        if (req.Chats is { Count: > 0 })
        {
            foreach (var c in req.Chats)
            {
                var exists = await db.ChatMessages.IgnoreQueryFilters().AnyAsync(x => x.Id == c.Id, ct);
                if (exists) continue;
                c.UserId = uid;
                db.ChatMessages.Add(c);
                merged++;
            }
        }

        if (req.Projects is { Count: > 0 })
        {
            foreach (var prj in req.Projects)
            {
                var local = await db.Projects.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == prj.Id, ct);
                if (local is not null && uid is not null && local.UserId != uid)
                {
                    continue;
                }

                if (local is null)
                {
                    prj.UserId = uid;
                    db.Projects.Add(prj);
                    merged++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, prj.UpdatedAt, prj.DeletedAt))
                {
                    SyncMergeRules.ApplyProjectFields(local, prj);
                    merged++;
                }
            }
        }

        // 先落盘新增条目，确保同批次 TimerSessions 可查到刚推入的 Item
        await db.SaveChangesAsync(ct);

        // 3) 离线双端计时冲突裁决（最新 StartedAt 胜出，旧会话自动封口结算不丢时长）
        TimerConflictResolution? timerResolution = null;
        if (req.TimerSessions is { Count: > 0 })
        {
            // 把当前服务端已有的活跃计时也纳入一起裁决
            var serverRunning = await db.Items
                .Where(x => x.DeletedAt == null && x.RunningSince != null && (uid == null || x.UserId == uid))
                .ToListAsync(ct);

            var allActive = new List<SyncTimerSessionDto>(req.TimerSessions);
            foreach (var sr in serverRunning)
            {
                if (!allActive.Any(a => a.ItemId == sr.Id && a.StartedAtUtc == sr.RunningSince!.Value))
                {
                    allActive.Add(new SyncTimerSessionDto(sr.Id, sr.DeviceId ?? "server", sr.RunningSince!.Value, null, true));
                }
            }

            timerResolution = TimerConflictResolver.ResolveActiveTimers(allActive);
            if (!string.IsNullOrWhiteSpace(timerResolution.Notice))
            {
                notices.Add(timerResolution.Notice);
            }

            foreach (var loser in timerResolution.SettledLosers)
            {
                var item = await db.Items.FirstOrDefaultAsync(x => x.Id == loser.ItemId && (uid == null || x.UserId == uid), ct);
                if (item is not null)
                {
                    item.RunningSince = null;
                    item.ActualMinutes = (item.ActualMinutes ?? 0) + loser.SettledMinutes;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }

            if (timerResolution.ActiveWinner is { } winner)
            {
                var winItem = await db.Items.FirstOrDefaultAsync(x => x.Id == winner.ItemId && (uid == null || x.UserId == uid), ct);
                if (winItem is not null)
                {
                    winItem.Status = ItemStatus.InProgress;
                    winItem.RunningSince = winner.StartedAtUtc;
                    winItem.StartedAt ??= winner.StartedAtUtc;
                    winItem.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
        }

        // 4) 脱敏时间区间批量上报（严禁写入任何窗口标题）
        if (req.UsageIntervals is { Count: > 0 })
        {
            foreach (var u in req.UsageIntervals)
            {
                if (u.EndUtc <= u.StartUtc) continue;
                var exists = await db.UsageSessions.IgnoreQueryFilters().AnyAsync(x => x.Id == u.Id, ct);
                if (exists) continue;

                db.UsageSessions.Add(new UsageSession
                {
                    Id = u.Id == Guid.Empty ? Guid.NewGuid() : u.Id,
                    AppId = u.AppName,
                    AppName = u.AppName,
                    StartAt = u.StartUtc,
                    EndAt = u.EndUtc,
                    DurationSeconds = (int)Math.Round((u.EndUtc - u.StartUtc).TotalSeconds),
                    IsEntertainment = u.AppKind == AppKind.Entertainment,
                    DeviceId = u.DeviceId,
                    UserId = uid
                });
                merged++;
            }
        }

        await db.SaveChangesAsync(ct);

        return new SyncPushResponse(true, DateTimeOffset.UtcNow, merged, notices, timerResolution);
    }
}
