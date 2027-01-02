using System.Text.Json;
using DayManager.Api;
using DayManager.Api.Modules.Sync;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Settings;
using DayManager.Core.Modules.Sync;
using DayManager.Data;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

/// <summary>
/// Phase 3（P3-1 多用户增量同步 + P3-2 离线双端计时冲突裁决与时间并集 + P3-3 云/本机扩展分流 + P3-4 部署与公网安全加固）验收测试。
/// </summary>
internal static class Phase3Checks
{
    public static void Run(Action<string, bool, string?> check)
    {
        var repoRoot = FindRepoRoot();
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-p3-{Guid.NewGuid():N}.db");

        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext()) { db.Database.Migrate(); }

            var policy = new PolicyRepository(factory);
            var accounts = new UserAccountRepository(factory);
            var gateway = new SyncGatewayService(factory, policy);

            var alice = accounts.RegisterAsync("p3_alice", "secret123", "Alice").GetAwaiter().GetResult().User!;
            var bob = accounts.RegisterAsync("p3_bob", "secret456", "Bob").GetAwaiter().GetResult().User!;

            // ==================== P3-1：双端交替 pull/push 最终一致 + 墓碑不复生 + 跨账号 100% 隔离 ====================
            var itemId = Guid.NewGuid();
            var t1 = DateTimeOffset.UtcNow.AddMinutes(-10);
            var t2 = DateTimeOffset.UtcNow.AddMinutes(-5);
            var t3 = DateTimeOffset.UtcNow.AddMinutes(-2);

            using (UserContext.BeginScope(alice.Id))
            {
                gateway.RegisterDeviceAsync("win-dev-a", "宿舍电脑", "Windows").GetAwaiter().GetResult();
                gateway.RegisterDeviceAsync("android-dev-b", "手机", "Android").GetAwaiter().GetResult();

                // 设备 A 推送新日程
                gateway.PushAsync(new SyncPushRequest("win-dev-a", Items: new List<Item>
                {
                    new() { Id = itemId, Title = "复习计网", Status = ItemStatus.Pending, UpdatedAt = t1 }
                })).GetAwaiter().GetResult();

                // 设备 B 软删除该日程（写墓碑）
                gateway.PushAsync(new SyncPushRequest("android-dev-b", Items: new List<Item>
                {
                    new() { Id = itemId, Title = "复习计网", Status = ItemStatus.Pending, UpdatedAt = t2, DeletedAt = t2 }
                })).GetAwaiter().GetResult();

                // 设备 A 离线后晚一点再推未删除修改 → 墓碑优先，绝不复生！
                gateway.PushAsync(new SyncPushRequest("win-dev-a", Items: new List<Item>
                {
                    new() { Id = itemId, Title = "复习计网（试图复生）", Status = ItemStatus.Done, UpdatedAt = t3, DeletedAt = null }
                })).GetAwaiter().GetResult();

                var alicePull = gateway.PullAsync(new SyncPullRequest(null, "win-dev-a")).GetAwaiter().GetResult();
                var syncedItem = alicePull.Items.FirstOrDefault(x => x.Id == itemId);
                check("P3-1.1 双端增量同步 + 墓碑优先：已软删除条目绝不因离线旧写而复生",
                    syncedItem is not null && syncedItem.DeletedAt is not null && alicePull.Devices.Count == 2,
                    $"deletedAt={syncedItem?.DeletedAt}, devices={alicePull.Devices.Count}");
            }

            using (UserContext.BeginScope(bob.Id))
            {
                var bobPull = gateway.PullAsync(new SyncPullRequest(null, "bob-pc")).GetAwaiter().GetResult();
                check("P3-1.2 多账号并发同步严格隔离：Bob 完全拉不到 Alice 的任何日程与设备",
                    bobPull.Items.Count == 0 && bobPull.Devices.Count == 1,
                    $"bobItems={bobPull.Items.Count}, bobDevs={bobPull.Devices.Count}");
            }

            // ==================== P3-2：单活跃计时冲突裁决 + 跨端时间区间并集 + 窗口标题严禁上云 ====================
            var taskXId = Guid.NewGuid();
            var taskYId = Guid.NewGuid();
            var startT1 = DateTimeOffset.UtcNow.AddMinutes(-50);
            var startT2 = DateTimeOffset.UtcNow.AddMinutes(-20);

            using (UserContext.BeginScope(alice.Id))
            {
                gateway.PushAsync(new SyncPushRequest("win-dev-a", Items: new List<Item>
                {
                    new() { Id = taskXId, Title = "任务 X", Status = ItemStatus.InProgress, ActualMinutes = 0, UpdatedAt = startT1 },
                    new() { Id = taskYId, Title = "任务 Y", Status = ItemStatus.InProgress, ActualMinutes = 0, UpdatedAt = startT2 }
                })).GetAwaiter().GetResult();

                var conflictPush = gateway.PushAsync(new SyncPushRequest(
                    "android-dev-b",
                    TimerSessions: new List<SyncTimerSessionDto>
                    {
                        new(taskXId, "win-dev-a", startT1, null, true),
                        new(taskYId, "android-dev-b", startT2, null, true)
                    },
                    UsageIntervals: new List<SyncUsageIntervalDto>
                    {
                        new(Guid.NewGuid(), startT1, startT1.AddMinutes(30), "win-dev-a", "Code", AppKind.Work),
                        new(Guid.NewGuid(), startT1.AddMinutes(15), startT1.AddMinutes(45), "android-dev-b", "Obsidian", AppKind.Work)
                    })).GetAwaiter().GetResult();

                var pullAfter = gateway.PullAsync(new SyncPullRequest(null, "win-dev-a")).GetAwaiter().GetResult();
                var itemX = pullAfter.Items.First(x => x.Id == taskXId);
                var itemY = pullAfter.Items.First(x => x.Id == taskYId);

                check("P3-2.1 离线双端计时冲突裁决：最新 StartedAt（任务 Y）胜出，旧会话（任务 X）在 T2 自动封口且保留 30 分钟不丢时长",
                    conflictPush.TimerResolution?.ActiveWinner?.ItemId == taskYId
                    && conflictPush.TimerResolution.SettledLosers.Count == 1
                    && itemX.RunningSince is null && itemX.ActualMinutes == 30
                    && itemY.RunningSince is not null && Math.Abs((itemY.RunningSince.Value - startT2).TotalSeconds) < 1,
                    $"xMins={itemX.ActualMinutes}, yRunning={itemY.RunningSince}");

                // 重叠区间 [0,30m] ∪ [15m,45m] = 45m (2700s)，绝不是 60m (3600s)
                var unionSec = TimerConflictResolver.ComputeCrossDeviceUnionSeconds(
                    pullAfter.UsageIntervals.Select(u => (u.StartUtc, u.EndUtc)));
                var payloadJson = JsonSerializer.Serialize(pullAfter);
                check("P3-2.2 跨端时间区间并集不翻倍（45m=2700s）且同步载荷物理不含 WindowTitle 窗口标题字段",
                    unionSec == 2700
                    && !payloadJson.Contains("WindowTitle", StringComparison.OrdinalIgnoreCase)
                    && !typeof(SyncUsageIntervalDto).GetProperties().Any(p => p.Name.Contains("Title", StringComparison.OrdinalIgnoreCase)),
                    $"unionSec={unionSec}");

                // 跨端忘停判定：电脑 5 小时没动，但手机 10 分钟前活跃 → 不误停
                var runawayWithPhoneActive = TimerConflictResolver.IsCrossDeviceRunaway(
                    DateTimeOffset.UtcNow.AddHours(-5),
                    new[] { DateTimeOffset.UtcNow.AddHours(-5), DateTimeOffset.UtcNow.AddMinutes(-10) },
                    DateTimeOffset.UtcNow);
                check("P3-2.3 跨端忘停保护以 max(各设备最近活跃时间) 为准，手机活跃时不误停",
                    !runawayWithPhoneActive, null);
            }

            // ==================== P3-3：云端 vs 本机扩展分流 ====================
            check("P3-3 云/本机扩展分流：cloud 扩展仅在云端跑、local 扩展仅在本机跑",
                SyncMergeRules.ShouldExecutePluginOnHost("cloud", isCloudServer: true)
                && !SyncMergeRules.ShouldExecutePluginOnHost("local", isCloudServer: true)
                && SyncMergeRules.ShouldExecutePluginOnHost("local", isCloudServer: false)
                && !SyncMergeRules.ShouldExecutePluginOnHost("cloud", isCloudServer: false),
                null);

            // ==================== P3-4：一键部署套件 + AUTH_ALLOW_REGISTER 开关 + IP 频率限制 ====================
            var prevRegEnv = Environment.GetEnvironmentVariable("AUTH_ALLOW_REGISTER");
            try
            {
                Environment.SetEnvironmentVariable("AUTH_ALLOW_REGISTER", "false");
                var cfg = new ConfigurationBuilder().Build();
                var regClosed = !ProgramEndpointsAuth.IsRegistrationAllowed(cfg);

                var limiter = new AuthRateLimiter(maxAttempts: 3, window: TimeSpan.FromMinutes(5));
                var ok1 = limiter.TryAcquire("1.2.3.4");
                var ok2 = limiter.TryAcquire("1.2.3.4");
                var ok3 = limiter.TryAcquire("1.2.3.4");
                var blocked4 = !limiter.TryAcquire("1.2.3.4");

                check("P3-4 部署套件就绪 + AUTH_ALLOW_REGISTER=false 关闭公网注册 + 登录/注册 IP 防爆破限流生效",
                    File.Exists(Path.Combine(repoRoot, "deploy", "Dockerfile"))
                    && File.Exists(Path.Combine(repoRoot, "deploy", "docker-compose.yml"))
                    && File.Exists(Path.Combine(repoRoot, "deploy", ".env.example"))
                    && File.Exists(Path.Combine(repoRoot, "deploy", "README.md"))
                    && regClosed && ok1 && ok2 && ok3 && blocked4,
                    null);
            }
            finally
            {
                Environment.SetEnvironmentVariable("AUTH_ALLOW_REGISTER", prevRegEnv);
            }
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DayManager.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }
}
