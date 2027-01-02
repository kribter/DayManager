using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Plugins;
using DayManager.Api.Modules.Sync;
using DayManager.Api.Modules.Schedule;
using DayManager.Api.Options;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Sync;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Plugins;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using DayManager.Data.Modules.Time;
using DayManager.Data.Modules.Timer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

/// <summary>
/// 全阶段代码审查收口回归测试（AppPaths、约定生命周期、promises 撤销、三类时间分离、L3 主题草稿安装、目标 Sync 与合并共享）。
/// </summary>
internal static class Phase5AuditFixes
{
    public static void Run(Action<string, bool, string?> check)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dm-audit-{Guid.NewGuid():N}");
        var dbFile = Path.Combine(tempRoot, "test.db");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. AppPaths.ResolveRoot 尊重 DAYMANAGER_DATA_DIR
            var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirEnvVar, tempRoot);
                var resolved = AppPaths.ResolveRoot("plugins");
                check("AUD-1 AppPaths.ResolveRoot 优先尊重 DAYMANAGER_DATA_DIR",
                    string.Equals(Path.GetFullPath(resolved), Path.GetFullPath(Path.Combine(tempRoot, "plugins")), StringComparison.OrdinalIgnoreCase),
                    resolved);
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirEnvVar, prevEnv);
            }

            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext()) { db.Database.Migrate(); }

            var policy = new PolicyRepository(factory);
            var items = new ItemRepository(factory);
            var promises = new PromiseRepository(factory);
            var logs = new ActionLogRepository(factory);

            // 2. PromiseRepository.MarkTriggeredAsync 一次性结案 / 周期推进 DueAt
            var now = DateTimeOffset.UtcNow;
            var oneShot = promises.AddStructuredPromiseAsync("一次性提醒", "到点", "弹通知", "无", PromiseUrgency.Weak, dueAt: now.AddMinutes(-5), isRecurring: false).GetAwaiter().GetResult();
            var weekly = promises.AddStructuredPromiseAsync("周报提醒", "每周", "弹通知", "无", PromiseUrgency.Weak, dueAt: now.AddMinutes(-5), isRecurring: true, scheduleExpr: "weekly").GetAwaiter().GetResult();
            promises.MarkTriggeredAsync(oneShot.Id, now).GetAwaiter().GetResult();
            promises.MarkTriggeredAsync(weekly.Id, now).GetAwaiter().GetResult();

            using (var db = factory.CreateDbContext())
            {
                var o = db.Promises.First(x => x.Id == oneShot.Id);
                var w = db.Promises.First(x => x.Id == weekly.Id);
                check("AUD-2 MarkTriggeredAsync 一次性约定自动 Done，周期约定自动推进 DueAt",
                    o.Status == PromiseStatus.Done && w.DueAt > now.AddDays(6),
                    $"oneShot={o.Status}, weeklyDue={w.DueAt}");
            }

            // 3. ActionLogRepository 撤销 promises
            var pBatch = Guid.NewGuid();
            var undoPromise = promises.AddStructuredPromiseAsync("可撤回约定", "规则", "动作", "边界", PromiseUrgency.Weak).GetAwaiter().GetResult();
            logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, undoPromise.Id, null, JsonSerializer.Serialize(new { undoPromise.Content }), "promises")
            }, "批量写入约定", batchId: pBatch).GetAwaiter().GetResult();
            var undoRes = logs.UndoBatchAsync(pBatch).GetAwaiter().GetResult();
            using (var db = factory.CreateDbContext())
            {
                var row = db.Promises.IgnoreQueryFilters().First(x => x.Id == undoPromise.Id);
                check("AUD-3 ActionLogRepository 支持整批撤销 promises（写入 DeletedAt 墓碑）",
                    undoRes.Success && undoRes.UndoneCount == 1 && row.DeletedAt is not null,
                    $"undone={undoRes.UndoneCount}, deleted={row.DeletedAt}");
            }

            // 4. ItemTools 允许 date + dueDate + sessionMinutes 同传，且不瞎填 EndAt
            var itemTools = new ItemTools(factory, items, logs, policy);
            var (outcomes, _) = itemTools.ExecuteAsync(new[]
            {
                new AiAction
                {
                    Op = "create_item",
                    Title = "数据库实验报告",
                    Date = "2027-01-03",
                    DueDate = "2027-01-08",
                    Time = "19:00",
                    EstimateMinutes = 120,
                    SessionMinutes = 30
                }
            }, "三类时间分离测试").GetAwaiter().GetResult();
            var createdId = outcomes.FirstOrDefault()?.Id;
            var createdItem = createdId is { } cid ? items.GetByIdAsync(cid).GetAwaiter().GetResult() : null;
            check("AUD-4 ItemTools 支持 date+dueDate+estimateMinutes+sessionMinutes 三类时间分离且不瞎填 EndAt",
                outcomes.Count == 1 && outcomes[0].Ok && createdItem is not null
                && createdItem.StartAt is not null && createdItem.EndAt is null
                && createdItem.DueAt is not null
                && createdItem.EstimateMinutes == 120 && createdItem.DurationMinutes == 30,
                outcomes.FirstOrDefault()?.Detail);

            // 5. PluginDraftService 支持 L3 theme.json 草稿校验与安装进 themes/
            var pluginsRoot = Path.Combine(tempRoot, "plugins");
            var themesRoot = Path.Combine(tempRoot, "themes");
            var draftDir = Path.Combine(pluginsRoot, ".drafts", "audit-blue");
            Directory.CreateDirectory(draftDir);
            File.WriteAllText(Path.Combine(draftDir, "theme.json"), JsonSerializer.Serialize(new
            {
                id = "audit-blue",
                name = "审计纯蓝",
                version = "1.0.0",
                tokens = new
                {
                    page_bg = "#FFFFFF",
                    card_bg = "#F8FAFC",
                    chat_bg = "#F0F4FF",
                    primary = "#1B57E8",
                    ddl_warning = "#D97706",
                    divider = "#E2E8F0",
                    text_primary = "#0F172A",
                    text_muted = "#64748B"
                }
            }));

            var reg = ToolRegistry.CreateCore();
            var stateStore = new PluginStateStore(policy);
            var credStore = new PluginCredentialStore(Path.Combine(tempRoot, "creds"));
            var host = new PluginHostService(reg, stateStore, credStore, logs, NullLogger<PluginHostService>.Instance, pluginsRoot);
            var dummyProxy = new AiProxy(new NoopHttpClientFactory(), new StaticOptionsMonitor<AiOptions>(new AiOptions()), NullLogger<AiProxy>.Instance);
            var drafts = new PluginDraftService(host, dummyProxy, NullLogger<PluginDraftService>.Instance);

            var prevDataEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirEnvVar, tempRoot);
                var pending = drafts.ScanPendingDraftsAsync().GetAwaiter().GetResult();
                var (okInstall, msgInstall) = drafts.ApproveAndInstallDraftAsync("audit-blue").GetAwaiter().GetResult();
                check("AUD-5 PluginDraftService 支持 L3 theme.json 草稿校验并安装至 themes/",
                    pending.Count == 1 && pending[0].Valid && okInstall && File.Exists(Path.Combine(themesRoot, "audit-blue", "theme.json")),
                    $"pending={pending.Count}, install={okInstall}:{msgInstall}");
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirEnvVar, prevDataEnv);
            }

            // 6. SyncGatewayService 同步 Projects（目标）及共享 ApplyItemFields 包含 ProjectId
            var sync = new SyncGatewayService(factory, policy);
            var projId = Guid.NewGuid();
            var proj = new Project
            {
                Id = projId,
                Name = "跨端同步测试目标",
                Status = ProjectStatus.Active,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            var pushRes = sync.PushAsync(new SyncPushRequest("win-test", Projects: new List<Project> { proj })).GetAwaiter().GetResult();
            var pullRes = sync.PullAsync(new SyncPullRequest(null, "win-test")).GetAwaiter().GetResult();
            var dstItem = new Item { Title = "old" };
            var srcItem = new Item { Title = "new", ProjectId = projId, Notes = "n1", EstimateMinutes = 60, DurationMinutes = 30 };
            SyncMergeRules.ApplyItemFields(dstItem, srcItem, "win-test");
            check("AUD-6 SyncGatewayService 增量同步 Projects（目标）且共享 ApplyItemFields 同步 ProjectId/备注/双估时",
                pushRes.Ok && pullRes.Projects is { Count: 1 } && pullRes.Projects[0].Id == projId
                && dstItem.ProjectId == projId && dstItem.Notes == "n1" && dstItem.EstimateMinutes == 60 && dstItem.DurationMinutes == 30,
                $"projCount={pullRes.Projects?.Count ?? 0}, projectIdMatch={dstItem.ProjectId == projId}");

            // 7. DeclarativeCardParser 与 generate_plugin_draft 已登记到 ToolRegistry 末尾
            check("AUD-7 ToolRegistry 已追加 generate_plugin_draft 且保留高影响工具顺序",
                reg.IsEnabled("generate_plugin_draft")
                && reg.KnownOpsForError().Contains("complete_next_step / delete_item / delete_memory / delete_goal"),
                null);

            // 8. 瞬时提醒不瞎加 30m、睡前提醒豁免 TooLate、有 duration / 真晚非睡眠触发 TooLate
            var tzLocal = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2027, 1, 2, 23, 0, 0));
            var day8 = new DateOnly(2027, 1, 2);
            var instant2316 = new Item { Title = "给导师发邮件", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 2, 23, 16, 0, tzLocal) };
            var sleepReminder = new Item { Title = "提醒准备睡觉", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 2, 23, 50, 0, tzLocal) };
            var lateWithDur = new Item { Title = "深夜联调", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 2, 23, 0, 0, tzLocal), DurationMinutes = 45 };
            var lateInstant = new Item { Title = "临时开会", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 2, 23, 50, 0, tzLocal) };

            var a8Instant = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day8, new[] { instant2316 }, Array.Empty<AiMemory>(), WorkEnd: new TimeOnly(23, 0)));
            var a8Sleep = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day8, new[] { sleepReminder }, Array.Empty<AiMemory>(), WorkEnd: new TimeOnly(23, 0)));
            var a8Dur = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day8, new[] { lateWithDur }, Array.Empty<AiMemory>(), WorkEnd: new TimeOnly(23, 0)));
            var a8LateInst = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day8, new[] { lateInstant }, Array.Empty<AiMemory>(), WorkEnd: new TimeOnly(23, 0)));
            check("AUD-8 瞬时提醒不默认加 30m 且睡前提醒跳过 TooLate；真正过晚仍精准提醒",
                a8Instant is null && a8Sleep is null
                && a8Dur is { Kind: ScheduleAdviceKind.TooLate } && a8Dur.Text.Contains("23:45") && a8Dur.Text.Contains("23:00")
                && a8LateInst is { Kind: ScheduleAdviceKind.TooLate } && a8LateInst.Text.Contains("排在 23:50"),
                $"inst={a8Instant}, sleep={a8Sleep}, dur={a8Dur}, lateInst={a8LateInst}");

            // 9. RestRoutineRules 优先级：手动 > 有效记忆 > 近 7 天活跃记录中位数(>=3) > 默认，且支持跨午夜
            var memSleep = new AiMemory { Id = Guid.NewGuid(), Content = "平时12点半睡觉", Category = MemoryCategory.Preference, Lifecycle = MemoryLifecycle.Permanent };
            var memNeedsConfirm = new AiMemory { Id = Guid.NewGuid(), Content = "平时2点睡觉", Category = MemoryCategory.Preference, Lifecycle = MemoryLifecycle.NeedsConfirm };
            var sampleList = new List<NightActivitySample>
            {
                new(new DateOnly(2026, 12, 29), new DateTimeOffset(2026, 12, 29, 8, 10, 0, tzLocal), new DateTimeOffset(2026, 12, 29, 23, 55, 0, tzLocal)),
                new(new DateOnly(2026, 12, 30), new DateTimeOffset(2026, 12, 30, 8, 20, 0, tzLocal), new DateTimeOffset(2026, 12, 31, 0, 10, 0, tzLocal)),
                new(new DateOnly(2026, 12, 31), new DateTimeOffset(2026, 12, 31, 8, 0, 0, tzLocal), new DateTimeOffset(2027, 1, 1, 0, 20, 0, tzLocal)),
                new(new DateOnly(2027, 1, 1), new DateTimeOffset(2027, 1, 1, 9, 0, 0, tzLocal), new DateTimeOffset(2027, 1, 2, 2, 30, 0, tzLocal))
            };
            var rManual = RestRoutineRules.Resolve("09:00", "01:00", new[] { memSleep }, sampleList);
            var rMemory = RestRoutineRules.Resolve("auto", "auto", new[] { memNeedsConfirm, memSleep }, sampleList);
            var rUsage = RestRoutineRules.Resolve("auto", "auto", new[] { memNeedsConfirm }, sampleList);
            var rFallback = RestRoutineRules.Resolve("auto", "auto", Array.Empty<AiMemory>(), sampleList.Take(2).ToList());
            var lateCross = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day8, new[] { lateInstant }, Array.Empty<AiMemory>(), WorkEnd: new TimeOnly(0, 30)));
            check("AUD-9 RestRoutineRules 级联推断（手动>有效记忆>7天中位数>默认）与跨午夜判定",
                rManual.WorkStart == new TimeOnly(9, 0) && rManual.WorkEnd == new TimeOnly(1, 0) && rManual.EndSource == RoutineSourceKind.ManualSetting
                && rMemory.WorkEnd == new TimeOnly(0, 30) && rMemory.EndSource == RoutineSourceKind.Memory && rMemory.SourceMemoryId == memSleep.Id
                && rUsage.WorkEnd == new TimeOnly(0, 15) && rUsage.EndSource == RoutineSourceKind.RecentUsage
                && rFallback.WorkEnd == RestRoutineRules.DefaultWorkEnd && rFallback.EndSource == RoutineSourceKind.Default
                && lateCross is null
                && RestRoutineRules.IsWithinWorkHours(new TimeOnly(0, 10), new TimeOnly(8, 0), new TimeOnly(0, 30)),
                $"manual={rManual.WorkStart}-{rManual.WorkEnd}, mem={rMemory.WorkEnd}({rMemory.EndSource}), usage={rUsage.WorkEnd}, fb={rFallback.EndSource}, lateCross={lateCross}");

            // 10. UsageRepository.GetRecentRoutineSamplesAsync 跨午夜采样
            var workRepo = new WorkSegmentRepository(factory);
            var usageRepo = new UsageRepository(factory, workRepo);
            var sDay = new DateOnly(2026, 12, 31);
            using (var db = factory.CreateDbContext())
            {
                db.UsageSessions.Add(new UsageSession
                {
                    Id = Guid.NewGuid(),
                    Platform = DevicePlatform.Windows,
                    AppId = "code.exe",
                    AppName = "VS Code",
                    StartAt = new DateTimeOffset(2026, 12, 31, 8, 5, 0, tzLocal),
                    EndAt = new DateTimeOffset(2026, 12, 31, 9, 0, 0, tzLocal),
                    DurationSeconds = 3300
                });
                db.UsageSessions.Add(new UsageSession
                {
                    Id = Guid.NewGuid(),
                    Platform = DevicePlatform.Windows,
                    AppId = "chrome.exe",
                    AppName = "Chrome",
                    StartAt = new DateTimeOffset(2026, 12, 31, 23, 30, 0, tzLocal),
                    EndAt = new DateTimeOffset(2027, 1, 1, 0, 45, 0, tzLocal),
                    DurationSeconds = 4500
                });
                db.SaveChanges();
            }
            var gotSamples = usageRepo.GetRecentRoutineSamplesAsync(new DateOnly(2027, 1, 2), 7).GetAwaiter().GetResult();
            var sampleDec31 = gotSamples.FirstOrDefault(x => x.NightDay == sDay);
            check("AUD-10 UsageRepository.GetRecentRoutineSamplesAsync 正确提取跨午夜首末活跃边界",
                sampleDec31 is not null
                && sampleDec31.FirstMorningActiveLocal?.LocalDateTime.Hour == 8
                && sampleDec31.LastNightActiveLocal?.LocalDateTime.Hour == 0
                && sampleDec31.LastNightActiveLocal?.LocalDateTime.Minute == 45,
                $"dec31={sampleDec31}");

            // 11. SettingsPage.xaml 含「一般作息」卡且严守禁用 TimePicker / RadioButton 守卫
            var settingsXamlPath = Path.Combine(AppPaths.ResolveRoot("src"), "DayManager.App", "Modules", "Settings", "SettingsPage.xaml");
            var settingsXaml = File.Exists(settingsXamlPath) ? File.ReadAllText(settingsXamlPath) : string.Empty;
            check("AUD-11 SettingsPage.xaml 开放「一般作息」卡且不含 TimePicker / RadioButton",
                settingsXaml.Contains("Text=\"一般作息\"")
                && settingsXaml.Contains("WorkStartChoices")
                && settingsXaml.Contains("WorkEndChoices")
                && !settingsXaml.Contains("<TimePicker")
                && !settingsXaml.Contains("RadioButton"),
                $"len={settingsXaml.Length}");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class NoopHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
