using System.IO.Compression;
using System.Text;
using DayManager.Core.Common;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1 · WP6（多用户账号隔离 + Token 鉴权 + 一键可读 Markdown/JSON/ZIP 导出）验收测试。
/// </summary>
internal static class Phase1WP6
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp6-{Guid.NewGuid():N}.db");
        var exportRoot = Path.Combine(Path.GetTempPath(), $"dm-wp6-exp-{Guid.NewGuid():N}");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            var accounts = new UserAccountRepository(factory);
            var itemRepo = new ItemRepository(factory);
            var memRepo = new MemoryRepository(factory);
            var promiseRepo = new PromiseRepository(factory);
            var goalRepo = new GoalRepository(factory, itemRepo);
            var achRepo = new AchievementRepository(factory);
            var chatRepo = new ChatRepository(factory);

            // 1. 注册两个不同账号 + 登录 + Token 校验 + 登出
            var regA = accounts.RegisterAsync("alice", "secret123", "Alice").GetAwaiter().GetResult();
            var regB = accounts.RegisterAsync("bob", "secret456", "Bob").GetAwaiter().GetResult();
            var dupA = accounts.RegisterAsync("alice", "another123").GetAwaiter().GetResult();

            check("WP6 账号注册签发有效 Token 且拒绝重名注册",
                regA.Ok && regB.Ok && !dupA.Ok
                && !string.IsNullOrWhiteSpace(regA.Token)
                && !string.IsNullOrWhiteSpace(regB.Token)
                && regA.User!.Id != regB.User!.Id,
                null);

            var validA = accounts.ValidateTokenAsync(regA.Token).GetAwaiter().GetResult();
            var badLogin = accounts.LoginAsync("alice", "wrongpass").GetAwaiter().GetResult();
            check("WP6 Token 鉴权通过且错误密码登录被拒",
                validA is not null && validA.Id == regA.User!.Id && !badLogin.Ok, null);

            // 2. 两个账号分别写入核心业务表（日程、目标、记忆、约定、足迹、对话），验证 100% 严格隔离、互不可见
            var today = new DateOnly(2027, 1, 1);
            using (UserContext.BeginScope(regA.User!.Id))
            {
                itemRepo.AddToDayAsync("Alice 的日程", today).GetAwaiter().GetResult();
                goalRepo.CreateAsync("Alice 的目标", "毕业", null).GetAwaiter().GetResult();
                memRepo.AddAsync("Alice 喜欢喝拿铁", "原话").GetAwaiter().GetResult();
                promiseRepo.AddStructuredPromiseAsync("Alice 的约定", "每天 8:00", "提醒", "无").GetAwaiter().GetResult();
                achRepo.AddAsync("Alice 投出论文").GetAwaiter().GetResult();
                chatRepo.AddAsync("user", "Alice 的聊天记录").GetAwaiter().GetResult();
            }

            using (UserContext.BeginScope(regB.User!.Id))
            {
                itemRepo.AddToDayAsync("Bob 的日程", today).GetAwaiter().GetResult();
                memRepo.AddAsync("Bob 喜欢打篮球", "原话").GetAwaiter().GetResult();

                var bItems = itemRepo.GetDayListAsync(today, 0).GetAwaiter().GetResult();
                var bGoals = goalRepo.GetAllAsync().GetAwaiter().GetResult();
                var bMems = memRepo.GetAllAsync().GetAwaiter().GetResult();
                var bPromises = promiseRepo.GetPendingAsync().GetAwaiter().GetResult();
                var bAchs = achRepo.GetRecentAsync(20).GetAwaiter().GetResult();
                var bChats = chatRepo.GetRecentAsync(20).GetAwaiter().GetResult();

                check("WP6 多用户隔离：Bob 登录后完全看不到 Alice 的日程/目标/记忆/约定/足迹/对话",
                    bItems.Count == 1 && bItems[0].Title == "Bob 的日程"
                    && bGoals.Count == 0
                    && bMems.Count == 1 && bMems[0].Content == "Bob 喜欢打篮球"
                    && bPromises.Count == 0
                    && bAchs.Count == 0
                    && bChats.Count == 0,
                    $"items={bItems.Count}, goals={bGoals.Count}, mems={bMems.Count}, promises={bPromises.Count}, achs={bAchs.Count}, chats={bChats.Count}");
            }

            using (UserContext.BeginScope(regA.User!.Id))
            {
                var aItems = itemRepo.GetDayListAsync(today, 0).GetAwaiter().GetResult();
                var aMems = memRepo.GetAllAsync().GetAwaiter().GetResult();
                check("WP6 多用户隔离：Alice 登录后也完全看不到 Bob 的数据",
                    aItems.Count == 1 && aItems[0].Title == "Alice 的日程"
                    && aMems.Count == 1 && aMems[0].Content == "Alice 喜欢喝拿铁",
                    null);
            }

            // 登出后 Token 失效
            var logoutOk = accounts.LogoutAsync(regA.Token).GetAwaiter().GetResult();
            var afterLogout = accounts.ValidateTokenAsync(regA.Token).GetAwaiter().GetResult();
            check("WP6 登出后旧 Token 立刻失效", logoutOk && afterLogout is null, null);

            // 3. 一键可读导出：生成包含 Markdown + JSON + ZIP 的完整备份，中文无乱码
            Directory.CreateDirectory(exportRoot);
            var fakeDbPath = Path.Combine(exportRoot, "daymanager.db");
            var exporter = new DataExportService(factory, fakeDbPath);
            using (UserContext.BeginScope(regA.User!.Id))
            {
                var exp = exporter.ExportAsync(DateTimeOffset.Now).GetAwaiter().GetResult();
                var mdPath = Path.Combine(exp.Directory, "daymanager-readable.md");
                var jsonPath = Path.Combine(exp.Directory, "daymanager-backup.json");
                var zipPath = Path.Combine(exp.Directory, "daymanager-backup.zip");

                var mdText = File.Exists(mdPath) ? File.ReadAllText(mdPath, Encoding.UTF8) : "";
                var jsonText = File.Exists(jsonPath) ? File.ReadAllText(jsonPath, Encoding.UTF8) : "";
                var zipHasEntries = false;
                if (File.Exists(zipPath))
                {
                    using var archive = ZipFile.OpenRead(zipPath);
                    zipHasEntries = archive.Entries.Any(e => e.Name == "daymanager-readable.md")
                        && archive.Entries.Any(e => e.Name == "daymanager-backup.json");
                }

                check("WP6 一键导出生成 Markdown + JSON + ZIP 完整备份包，涵盖 5 大模块且中文无乱码",
                    File.Exists(mdPath) && File.Exists(jsonPath) && File.Exists(zipPath)
                    && zipHasEntries
                    && mdText.Contains("Alice 的日程") && mdText.Contains("Alice 的目标")
                    && mdText.Contains("Alice 喜欢喝拿铁") && mdText.Contains("Alice 的约定")
                    && mdText.Contains("Alice 投出论文")
                    && jsonText.Contains("Alice 的日程") && jsonText.Contains("Alice 投出论文"),
                    $"files={exp.Files}, mdLen={mdText.Length}, jsonLen={jsonText.Length}");
            }
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
            try { if (Directory.Exists(exportRoot)) Directory.Delete(exportRoot, true); } catch { }
        }
    }
}
