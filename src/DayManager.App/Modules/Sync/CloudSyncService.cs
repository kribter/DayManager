using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Infrastructure;
using DayManager.App.UI.Messages;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Sync;
using DayManager.Data;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;

namespace DayManager.App.Modules.Sync;

/// <summary>
/// Phase 3 · P3-3 桌面端离线优先双模式增量同步服务（迁移至 Modules/Sync 与 Core/Api 对称）：
/// - 独立使用允许系统代理的 PublicCloudHttp（不误用本机禁代理 HttpClient）；
/// - 复用 Core.SyncMergeRules.Apply*Fields（单一合并真相源，零字段漂移）；
/// - 覆盖 Items / Memories / Projects(Goals) / Promises / Achievements / Chats / TimerSessions / 脱敏 UsageIntervals；
/// - 内置启动自动同步 + 5 分钟 PeriodicTimer + ItemsChangedMessage 10 秒防抖推送；
/// - 支持账号密码登录/注册与已连设备列表查询。
/// </summary>
public sealed class CloudSyncService : IDisposable
{
    public const string KeyCloudUrl = "sync.cloud_url";
    public const string KeyCloudToken = "sync.cloud_token";
    public const string KeyLastCursorUtc = "sync.last_cursor_utc";
    public const string KeyDeviceId = "sync.device_id";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient PublicCloudHttp = new(new HttpClientHandler { UseProxy = true })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly PolicyRepository _policy;

    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _debounceCts;
    private int _syncing;

    public CloudSyncService(IDbContextFactory<AppDbContext> factory, PolicyRepository policy)
    {
        _factory = factory;
        _policy = policy;
    }

    public bool IsCloudConfigured =>
        !string.IsNullOrWhiteSpace(Preferences.Default.Get(KeyCloudUrl, string.Empty))
        && !string.IsNullOrWhiteSpace(Preferences.Default.Get(KeyCloudToken, string.Empty));

    public string GetOrCreateDeviceId()
    {
        var id = Preferences.Default.Get(KeyDeviceId, string.Empty);
        if (string.IsNullOrWhiteSpace(id))
        {
            id = $"win-{Guid.NewGuid():N}"[..16];
            Preferences.Default.Set(KeyDeviceId, id);
        }

        return id;
    }

    public void StartBackgroundLoop()
    {
        if (_loopCts is not null) return;
        _loopCts = new CancellationTokenSource();
        var ct = _loopCts.Token;

        WeakReferenceMessenger.Default.Register<ItemsChangedMessage>(this, (_, _) => QueueDebouncedSync());

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (IsCloudConfigured)
                {
                    await SyncNowAsync(ct);
                }

                using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (IsCloudConfigured)
                    {
                        await SyncNowAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                CrashLogger.Write("CloudSyncService 后台循环异常", ex);
            }
        }, ct);
    }

    private void QueueDebouncedSync()
    {
        if (!IsCloudConfigured) return;
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cts.Token);
                await SyncNowAsync(cts.Token);
            }
            catch (OperationCanceledException) { }
        });
    }

    public async Task<(bool Ok, string Token, string Message)> LoginOrRegisterAsync(
        string cloudUrl,
        string email,
        string password,
        bool isRegister,
        CancellationToken ct = default)
    {
        var url = (cloudUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            return (false, string.Empty, "请填写云端服务地址、邮箱和密码。");
        }

        try
        {
            var endpoint = isRegister ? "/api/auth/register" : "/api/auth/login";
            using var resp = await PublicCloudHttp.PostAsJsonAsync(
                $"{url}{endpoint}",
                new { email = email.Trim(), password },
                JsonOpts,
                ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, string.Empty, $"{(isRegister ? "注册" : "登录")}失败（HTTP {(int)resp.StatusCode}）：{body}");
            }

            using var doc = JsonDocument.Parse(body);
            var token = doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(token))
            {
                return (false, string.Empty, "服务端未返回登录令牌。");
            }

            Preferences.Default.Set(KeyCloudUrl, url);
            Preferences.Default.Set(KeyCloudToken, token);
            return (true, token, isRegister ? "注册并登录成功。" : "登录成功。");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"无法连接云端：{ex.Message}");
        }
    }

    public async Task<List<SyncDeviceInfo>> GetDevicesAsync(CancellationToken ct = default)
    {
        var cloudUrl = Preferences.Default.Get(KeyCloudUrl, string.Empty).Trim().TrimEnd('/');
        var token = Preferences.Default.Get(KeyCloudToken, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cloudUrl) || string.IsNullOrWhiteSpace(token))
        {
            return new List<SyncDeviceInfo>();
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{cloudUrl}/api/sync/devices");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await PublicCloudHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new List<SyncDeviceInfo>();
            return await resp.Content.ReadFromJsonAsync<List<SyncDeviceInfo>>(JsonOpts, ct) ?? new List<SyncDeviceInfo>();
        }
        catch
        {
            return new List<SyncDeviceInfo>();
        }
    }

    public async Task<(bool Ok, string Message)> SyncNowAsync(CancellationToken ct = default)
    {
        var cloudUrl = Preferences.Default.Get(KeyCloudUrl, string.Empty).Trim().TrimEnd('/');
        var token = Preferences.Default.Get(KeyCloudToken, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cloudUrl) || string.IsNullOrWhiteSpace(token))
        {
            return (false, "当前为单机本地模式（未配置云端地址与账号令牌）。");
        }

        if (Interlocked.CompareExchange(ref _syncing, 1, 0) != 0)
        {
            return (true, "正在同步中…");
        }

        try
        {
            var deviceId = GetOrCreateDeviceId();
            var cursorRaw = await _policy.GetRawAsync(KeyLastCursorUtc, ct);
            DateTimeOffset? sinceUtc = DateTimeOffset.TryParse(cursorRaw, out var parsed) ? parsed : null;
            var since = sinceUtc ?? DateTimeOffset.MinValue;

            await using var db = await _factory.CreateDbContextAsync(ct);

            var changedItems = await db.Items.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);
            var changedMemories = await db.AiMemories.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);
            var changedProjects = await db.Projects.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);
            var changedPromises = await db.Promises.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);
            var changedAchievements = await db.Achievements.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);
            var changedChats = await db.ChatMessages.IgnoreQueryFilters().Where(x => x.UpdatedAt > since).ToListAsync(ct);

            var activeTimers = await db.Items.IgnoreQueryFilters()
                .Where(x => x.DeletedAt == null && x.RunningSince != null)
                .Select(x => new SyncTimerSessionDto(x.Id, deviceId, x.RunningSince!.Value.ToUniversalTime(), null, true))
                .ToListAsync(ct);

            var usageCutoff = DateTimeOffset.UtcNow.AddDays(-7);
            var recentUsage = await db.UsageSessions.IgnoreQueryFilters()
                .Where(x => x.UpdatedAt > since && x.StartAt >= usageCutoff)
                .Select(u => new SyncUsageIntervalDto(
                    u.Id,
                    u.StartAt.ToUniversalTime(),
                    u.EndAt.ToUniversalTime(),
                    deviceId,
                    u.AppName ?? u.AppId ?? string.Empty,
                    u.IsEntertainment ? AppKind.Entertainment : AppKind.Neutral))
                .ToListAsync(ct);

            // 1) Push 全表增量变更（含软删除墓碑与脱敏区间）
            var pushReq = new SyncPushRequest(
                deviceId,
                Items: changedItems,
                Memories: changedMemories,
                Promises: changedPromises,
                Achievements: changedAchievements,
                Chats: changedChats,
                TimerSessions: activeTimers,
                UsageIntervals: recentUsage,
                Projects: changedProjects);
            using var pushMsg = new HttpRequestMessage(HttpMethod.Post, $"{cloudUrl}/api/sync/push");
            pushMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            pushMsg.Content = JsonContent.Create(pushReq, options: JsonOpts);

            using var pushResp = await PublicCloudHttp.SendAsync(pushMsg, ct);
            if (!pushResp.IsSuccessStatusCode)
            {
                return (false, $"推送失败（HTTP {(int)pushResp.StatusCode}），本地数据已安全保留，稍后重试。");
            }

            // 2) Pull 云端增量变更
            using var pullMsg = new HttpRequestMessage(HttpMethod.Post, $"{cloudUrl}/api/sync/pull");
            pullMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            pullMsg.Content = JsonContent.Create(new SyncPullRequest(sinceUtc, deviceId), options: JsonOpts);

            using var pullResp = await PublicCloudHttp.SendAsync(pullMsg, ct);
            if (!pullResp.IsSuccessStatusCode)
            {
                return (false, $"拉取失败（HTTP {(int)pullResp.StatusCode}）。");
            }

            var pulled = await pullResp.Content.ReadFromJsonAsync<SyncPullResponse>(JsonOpts, ct);
            if (pulled is null)
            {
                return (false, "云端返回同步载荷为空。");
            }

            var applied = 0;
            foreach (var remoteItem in pulled.Items)
            {
                var local = await db.Items.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == remoteItem.Id, ct);
                if (local is null)
                {
                    remoteItem.UserId = null;
                    db.Items.Add(remoteItem);
                    applied++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, remoteItem.UpdatedAt, remoteItem.DeletedAt))
                {
                    SyncMergeRules.ApplyItemFields(local, remoteItem);
                    applied++;
                }
            }

            foreach (var remoteMem in pulled.Memories)
            {
                var local = await db.AiMemories.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == remoteMem.Id, ct);
                if (local is null)
                {
                    remoteMem.UserId = null;
                    db.AiMemories.Add(remoteMem);
                    applied++;
                }
                else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, remoteMem.UpdatedAt, remoteMem.DeletedAt))
                {
                    SyncMergeRules.ApplyMemoryFields(local, remoteMem);
                    applied++;
                }
            }

            if (pulled.Projects is { Count: > 0 })
            {
                foreach (var remotePrj in pulled.Projects)
                {
                    var local = await db.Projects.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == remotePrj.Id, ct);
                    if (local is null)
                    {
                        remotePrj.UserId = null;
                        db.Projects.Add(remotePrj);
                        applied++;
                    }
                    else if (SyncMergeRules.ShouldAcceptIncoming(local.UpdatedAt, local.DeletedAt, remotePrj.UpdatedAt, remotePrj.DeletedAt))
                    {
                        SyncMergeRules.ApplyProjectFields(local, remotePrj);
                        applied++;
                    }
                }
            }

            foreach (var remoteAch in pulled.Achievements)
            {
                if (await db.Achievements.IgnoreQueryFilters().AnyAsync(x => x.Id == remoteAch.Id, ct)) continue;
                remoteAch.UserId = null;
                db.Achievements.Add(remoteAch);
                applied++;
            }

            foreach (var remoteChat in pulled.Chats)
            {
                if (await db.ChatMessages.IgnoreQueryFilters().AnyAsync(x => x.Id == remoteChat.Id, ct)) continue;
                remoteChat.UserId = null;
                db.ChatMessages.Add(remoteChat);
                applied++;
            }

            await db.SaveChangesAsync(ct);
            await _policy.SetAsync(KeyLastCursorUtc, pulled.ServerCursorUtc.ToString("O"), PolicySource.System, "云同步游标更新", ct);

            var pushedCount = changedItems.Count + changedMemories.Count + changedProjects.Count + changedPromises.Count + changedAchievements.Count + changedChats.Count;
            return (true, $"同步完成：上传 {pushedCount} 条，合并 {applied} 条（已连设备 {pulled.Devices.Count} 台）。");
        }
        catch (Exception ex)
        {
            return (false, $"当前离线或无法连接云端（本地功能不受影响）：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _syncing, 0);
        }
    }

    public void Dispose()
    {
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
