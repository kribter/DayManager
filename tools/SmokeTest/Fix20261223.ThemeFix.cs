// 2026-12-23 21:00 现场修复：设置里切深浅时「切换界面主题」抛 DbUpdateConcurrencyException。
//
// 根因：policy_settings 里 app.theme 这一行的 Id 是旧格式（32 位、无连字符），其余行都是 36 位
// 带连字符大写 GUID。按 Key 读得到，但 EF 的 UPDATE 按 36 位 Id 匹配不到 → 影响 0 行 → 抛并发异常。
// 修法：迁移 NormalizeLegacyPolicyIds 把 32 位旧 Id 补成 36 位（只动 policy_settings）。
//
// 这里用临时库真的跑一遍：先造旧格式行复现异常 → 跑迁移 → 再写就成功。不碰真库。

using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261223ThemeFix
{
    private const string LegacyId = "DE37CBD692424FBB8B699D21477A897E";

    public static void Run(Action<string, bool, string?> check)
    {
        RunAsync(check).GetAwaiter().GetResult();
    }

    private sealed class TempFactory(string dbFile) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbFile}")
                .Options;
            return new AppDbContext(options);
        }
    }

    private static string? FindSrcRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                var src = Path.Combine(dir.FullName, "src");
                if (Directory.Exists(Path.Combine(src, "DayManager.App")))
                {
                    return src;
                }

                dir = dir.Parent;
            }
        }

        return null;
    }

    private static string ReadSource(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        return File.Exists(full) ? File.ReadAllText(full) : string.Empty;
    }

    private static async Task<string?> ScalarAsync(AppDbContext db, string sql)
    {
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        void C(string name, bool ok, string? detail = null) => check(name, ok, detail);

        var src = FindSrcRoot();
        var migRel = Path.Combine("DayManager.Data", "Migrations", "20261223133000_NormalizeLegacyPolicyIds.cs");
        var mig = src is null ? "" : ReadSource(src, migRel);
        var u = mig.IndexOf("protected override void Up", StringComparison.Ordinal);
        var d = u > 0 ? mig.IndexOf("protected override void Down", u, StringComparison.Ordinal) : -1;
        var up = u > 0 ? mig[u..(d > 0 ? d : mig.Length)] : "";
        var down = d > 0 ? mig[d..] : "";

        C("T-01 修复迁移在：NormalizeLegacyPolicyIds 只把 policy_settings 的 32 位旧 Id 补成 36 位；无删表/删列；Down 不回退",
            mig.Contains("NormalizeLegacyPolicyIds")
            && up.Contains("UPDATE policy_settings") && up.Contains("length(Id) = 32") && up.Contains("Id NOT LIKE '%-%'")
            && up.Contains("substr(Id, 1, 8)") && up.Contains("substr(Id, 21, 12)")
            && !up.Contains("DROP ") && !up.Contains("DELETE ") && !up.Contains("DropTable") && !up.Contains("DropColumn")
            && !down.Contains("UPDATE "),
            $"mig={mig.Length} up={up.Length}");

        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-themefix-{Guid.NewGuid():N}.db");
        try
        {
            var fac = new TempFactory(dbFile);
            await using (var db = fac.CreateDbContext())
            {
                // 先只迁到「记忆轮」那一版，模拟修复前的老库。
                await db.GetService<IMigrator>().MigrateAsync("20261223122051_AddMemorySubject");
            }

            var normalId = Guid.NewGuid().ToString("D").ToUpperInvariant();
            await using (var db = fac.CreateDbContext())
            {
                // 旧格式的 app.theme 行（与真库一致：32 位无连字符、值 light、Source=User、Version=1）。
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO policy_settings (Id, Key, Value, DefaultValue, Source, Version, CreatedAt, UpdatedAt) "
                    + "VALUES ({0}, 'app.theme', 'light', 'system', 2, 1, 1793202927775, 1796047649059)", LegacyId);
                // 一条正常 36 位的行：迁移不应碰它。
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO policy_settings (Id, Key, Value, DefaultValue, Source, Version, CreatedAt, UpdatedAt) "
                    + "VALUES ({0}, 'ui.smoke.keep', '1', '1', 2, 1, 1793202927775, 1796047649059)", normalId);
            }

            var repo = new PolicyRepository(fac);
            var beforeLen = "";
            await using (var db = fac.CreateDbContext())
            {
                beforeLen = await ScalarAsync(db, "SELECT length(Id) FROM policy_settings WHERE Key = 'app.theme'") ?? "";
            }

            // 复现：旧格式行按 Key 读得到，但更新匹配 0 行。
            var failedBefore = false;
            try
            {
                await repo.SetAsync(PolicyKeys.AppTheme, "dark", PolicySource.User, "smoke-themefix");
            }
            catch (DbUpdateConcurrencyException)
            {
                failedBefore = true;
            }

            C("T-02 复现旧 bug：旧格式 app.theme（32 位 Id）走 PolicyRepository.SetAsync → DbUpdateConcurrencyException（与 20:57 crash 日志一致）",
                beforeLen == "32" && failedBefore);

            await using (var db = fac.CreateDbContext())
            {
                await db.Database.MigrateAsync(); // 只会在已有 36 位行之外补跑新迁移
            }

            string? afterId = null;
            string? afterLen = null;
            string? keepId = null;
            var historyHas = "";
            await using (var db = fac.CreateDbContext())
            {
                afterId = await ScalarAsync(db, "SELECT Id FROM policy_settings WHERE Key = 'app.theme'");
                afterLen = await ScalarAsync(db, "SELECT length(Id) FROM policy_settings WHERE Key = 'app.theme'");
                keepId = await ScalarAsync(db, "SELECT Id FROM policy_settings WHERE Key = 'ui.smoke.keep'");
                historyHas = await ScalarAsync(db, "SELECT count(*) FROM __EFMigrationsHistory WHERE MigrationId = '20261223133000_NormalizeLegacyPolicyIds'") ?? "";
            }

            C("T-03 迁移后：app.theme 的 Id 由 32 位旧格式变 36 位带连字符大写；同时 36 位行原样不动",
                afterLen == "36" && afterId == "DE37CBD6-9242-4FBB-8B69-9D21477A897E"
                && keepId == normalId
                && historyHas == "1",
                $"len={afterLen} id={afterId} keep={(keepId == normalId)} history={historyHas}");

            var darkOk = false;
            var lightOk = false;
            try
            {
                await repo.SetAsync(PolicyKeys.AppTheme, "dark", PolicySource.User);
                await using (var db = fac.CreateDbContext())
                {
                    var row = await db.PolicySettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == PolicyKeys.AppTheme);
                    darkOk = row is not null && row.Value == "dark" && row.Source == PolicySource.User && row.Version > 1;
                }

                await repo.SetAsync(PolicyKeys.AppTheme, "light", PolicySource.User);
                await using (var db = fac.CreateDbContext())
                {
                    var row = await db.PolicySettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == PolicyKeys.AppTheme);
                    lightOk = row is not null && row.Value == "light";
                }
            }
            catch (DbUpdateConcurrencyException)
            {
                // darkOk / lightOk 保持 false
            }

            C("T-04 迁移后外观选择存得住了：SetAsync(app.theme,dark) → Value=dark / Source=User / Version 递增；再切 light 也成功",
                darkOk && lightOk);

            // 全新库从零迁到最新：新迁移在历史里；再 Migrate 一次幂等。
            var freshFile = Path.Combine(Path.GetTempPath(), $"dm-smoke-themefix-fresh-{Guid.NewGuid():N}.db");
            try
            {
                var freshFac = new TempFactory(freshFile);
                await using (var db = freshFac.CreateDbContext())
                {
                    await db.Database.MigrateAsync();
                    await db.Database.MigrateAsync();
                }

                await using (var db = freshFac.CreateDbContext())
                {
                    var hasNew = await ScalarAsync(db, "SELECT count(*) FROM __EFMigrationsHistory WHERE MigrationId = '20261223133000_NormalizeLegacyPolicyIds'") ?? "";
                    var count = await ScalarAsync(db, "SELECT count(*) FROM policy_settings") ?? "";
                    C("T-05 全新库 Migrate 到最新：历史含 NormalizeLegacyPolicyIds；重复 Migrate 幂等；空表不受影响",
                        hasNew == "1" && count == "0", $"has={hasNew} rows={count}");
                }

                var freshRepo = new PolicyRepository(freshFac);
                await freshRepo.SetAsync(PolicyKeys.AppTheme, "dark", PolicySource.User);
                await using (var db = freshFac.CreateDbContext())
                {
                    var row = await db.PolicySettings.AsNoTracking().FirstOrDefaultAsync(x => x.Key == PolicyKeys.AppTheme);
                    C("T-06 全新库（无旧行）第一次写 app.theme 正常：插入后 Value=dark",
                        row is not null && row.Value == "dark" && row.Source == PolicySource.User);
                }
            }
            finally
            {
                try { File.Delete(freshFile); } catch { }
            }
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }

        // 源码接线：外观选择只走这一条写库路径；失败仍记 crash 日志（不静默吞）。
        var themeSvc = src is null ? "" : ReadSource(src, Path.Combine("DayManager.App", "UI", "ThemeService.cs"));
        var appearance = src is null ? "" : ReadSource(src, Path.Combine("DayManager.App", "Modules", "Settings", "SettingsViewModel.Appearance.cs"));
        C("T-07 接线：ThemeService.SetAsync 仍经 PolicyRepository.SetAsync(AppTheme, Mode, User) 落库；ApplyThemeAsync 失败仍记「切换界面主题」",
            themeSvc.Contains("await _policy.SetAsync(PolicyKeys.AppTheme, Mode, PolicySource.User)")
            && appearance.Contains("await _theme.SetAsync(mode)")
            && appearance.Contains("CrashLogger.Write(\"切换界面主题\", ex)"));
    }
}
