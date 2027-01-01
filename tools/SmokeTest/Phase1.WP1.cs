using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Memory;
using DayManager.Data;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Proactive;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1 · WP1（记忆系统升级：三分类 + 四档生命周期 + 自动清理/降级 + 联动静默约定 + 顺手记撤回）验收测试。
/// </summary>
internal static class Phase1WP1
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp1-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            var memRepo = new MemoryRepository(factory);
            var promiseRepo = new PromiseRepository(factory);
            var now = DateTimeOffset.Now;

            // 1. 纯规则：短期事件日 + 1 天 23:59 到期 vs 7 天兜底
            var evDay = new DateOnly(2027, 1, 10);
            var expWithEv = MemoryLifecycleRules.ComputeShortTermExpiry(evDay, now);
            check("WP1 短期记忆事件日到期 = 事件日+1天 23:59",
                expWithEv.LocalDateTime.Date == new DateTime(2027, 1, 11)
                && expWithEv.LocalDateTime.Hour == 23 && expWithEv.LocalDateTime.Minute == 59,
                $"got {expWithEv:O}");

            var expFallback = MemoryLifecycleRules.ComputeShortTermExpiry(null, now);
            check("WP1 短期记忆无事件日默认 7 天兜底",
                Math.Abs((expFallback - now).TotalDays - 7) < 0.01,
                $"got {(expFallback - now).TotalDays:F2}d");

            // 2. 仓储巡检：短期到期自动软删（带墓碑）+ 阶段到期自动转待确认
            var expiredShort = memRepo.AddAsync(
                "下周二实习面试", "用户原话",
                category: MemoryCategory.Recent,
                lifecycle: MemoryLifecycle.ShortTerm,
                expiresAt: now.AddHours(-1)).GetAwaiter().GetResult();

            var expiredPhase = memRepo.AddAsync(
                "本学期周三上午满课", "用户原话",
                category: MemoryCategory.Preference,
                lifecycle: MemoryLifecycle.Phase,
                expiresAt: now.AddMinutes(-5)).GetAwaiter().GetResult();

            var fallbackShort = memRepo.AddAsync(
                "这两天感冒有点累", "用户原话",
                category: MemoryCategory.Recent,
                lifecycle: MemoryLifecycle.ShortTerm,
                expiresAt: null).GetAwaiter().GetResult();

            var (deleted, moved) = memRepo.RunLifecycleMaintenanceAsync(now.AddDays(8)).GetAwaiter().GetResult();
            check("WP1 生命周期巡检：到期短期（事件日+7天兜底）自动软删，阶段到期转待确认",
                deleted == 2 && moved == 1,
                $"deleted={deleted}, moved={moved}");

            var shortAfter = memRepo.GetByIdAsync(expiredShort.Id, includeDeleted: true).GetAwaiter().GetResult();
            check("WP1 短期到期软删保留墓碑（DeletedAt != null）",
                shortAfter is not null && shortAfter.DeletedAt != null, null);

            var phaseAfter = memRepo.GetByIdAsync(expiredPhase.Id).GetAwaiter().GetResult();
            check("WP1 阶段到期转待确认且停止作为主动约束/摘要来源",
                phaseAfter is not null
                && phaseAfter.Lifecycle == MemoryLifecycle.NeedsConfirm
                && !MemoryLifecycleRules.IsActiveConstraint(phaseAfter)
                && !MemorySummaryText.IsSummarySource(phaseAfter),
                null);

            // 3. 提前结案短期记忆
            var earlyShort = memRepo.AddAsync(
                "这周赶计网大作业", "用户原话",
                category: MemoryCategory.Recent,
                lifecycle: MemoryLifecycle.ShortTerm,
                expiresAt: now.AddDays(5)).GetAwaiter().GetResult();
            var earlyOk = memRepo.EarlyCloseShortTermAsync(earlyShort.Id, now).GetAwaiter().GetResult();
            var earlyRow = memRepo.GetByIdAsync(earlyShort.Id, includeDeleted: true).GetAwaiter().GetResult();
            check("WP1 事件驱动提前结案短期记忆写墓碑",
                earlyOk && earlyRow is not null && earlyRow.DeletedAt != null, null);

            // 4. 连续 2 次否掉同一记忆触发的建议 → 自动转待确认
            var ruleMem = memRepo.AddAsync(
                "晚上 9 点后别排难事", "用户原话",
                category: MemoryCategory.Rule,
                lifecycle: MemoryLifecycle.Permanent).GetAwaiter().GetResult();

            var rej1 = memRepo.RecordRejectionAsync(ruleMem.Id).GetAwaiter().GetResult();
            var rej2 = memRepo.RecordRejectionAsync(ruleMem.Id).GetAwaiter().GetResult();
            var afterRej = memRepo.GetByIdAsync(ruleMem.Id).GetAwaiter().GetResult();
            check("WP1 连续 2 次否掉同一记忆自动转待确认且不再主动约束",
                !rej1 && rej2
                && afterRej is not null
                && afterRej.Lifecycle == MemoryLifecycle.NeedsConfirm
                && afterRej.RejectCount == 2
                && !MemoryLifecycleRules.IsActiveConstraint(afterRej),
                null);

            // 5. 待确认点击「继续有效」恢复常驻并清零否掉计数
            var confirmOk = memRepo.ConfirmValidAsync(ruleMem.Id).GetAwaiter().GetResult();
            var afterConfirm = memRepo.GetByIdAsync(ruleMem.Id).GetAwaiter().GetResult();
            check("WP1 待确认点继续有效恢复常驻并清零 RejectCount",
                confirmOk && afterConfirm is not null
                && afterConfirm.Lifecycle == MemoryLifecycle.Permanent
                && afterConfirm.RejectCount == 0
                && MemoryLifecycleRules.IsActiveConstraint(afterConfirm),
                null);

            // 6. 删除被某条约定引用的记忆 → 该约定自动切入已静默
            var linkedMem = memRepo.AddAsync("周五晚上看周报", "用户原话", category: MemoryCategory.Rule).GetAwaiter().GetResult();
            Guid linkedPromiseId;
            using (var db = factory.CreateDbContext())
            {
                var p = new Promise
                {
                    Content = "周五 20:00 提醒看周报",
                    DueAt = now.AddDays(2),
                    MemoryRefId = linkedMem.Id,
                    IsSilenced = false
                };
                db.Promises.Add(p);
                db.SaveChanges();
                linkedPromiseId = p.Id;
            }

            memRepo.DeleteAsync(linkedMem.Id).GetAwaiter().GetResult();
            using (var db = factory.CreateDbContext())
            {
                var pAfter = db.Promises.FirstOrDefault(x => x.Id == linkedPromiseId);
                check("WP1 删除被约定引用的记忆时该约定自动切入已静默",
                    pAfter is not null && pAfter.IsSilenced, null);
            }

            // 7. 用户手动编辑过的条目，每日整理绝不改写
            var editedMem = memRepo.AddAsync("我是夜猫子", "你自己写的", userEdited: true).GetAwaiter().GetResult();
            check("WP1 用户手动编辑过的条目每日整理不得改写",
                !MemoryLifecycleRules.CanAutoDistillOverwrite(editedMem), null);

            // 8. 短期高频重复晋升检测
            var listForPromo = new List<AiMemory>
            {
                new() { Id = Guid.NewGuid(), Content = "晚上九点以后学不动了", Category = MemoryCategory.Recent, Lifecycle = MemoryLifecycle.ShortTerm }
            };
            check("WP1 短期高频重复检测可触发晋升待确认",
                MemoryLifecycleRules.ShouldProposePromotion(listForPromo, "晚上九点以后学不动"), null);

            // 9. 源码守卫：ChatBubble + ChatPage 顺手记极淡提示撤回 + MePage 三分类筛选与待确认按钮
            var root = FindSrcRoot();
            var chatBubbleSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Chat", "ChatBubble.cs"));
            var chatPageSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Chat", "ChatPage.xaml"));
            var mePageSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Memory", "MePage.xaml"));

            check("WP1 聊天顺手记极淡提示与撤回按钮已挂接",
                chatBubbleSrc.Contains("HasMemorySavedHint") && chatBubbleSrc.Contains("已记 ")
                && chatPageSrc.Contains("MemorySavedHintText"), null);

            check("WP1 我页已挂接三分类筛选、时效小标与待确认双出口按钮",
                mePageSrc.Contains("FilterMemoryCategoryCommand")
                && mePageSrc.Contains("LifecycleLabel")
                && mePageSrc.Contains("ConfirmMemoryValidCommand")
                && mePageSrc.Contains("QuickDeleteNeedsConfirmCommand"), null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }
    }

    private static string FindSrcRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "DayManager.App")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return Path.Combine(Environment.CurrentDirectory, "src");
    }
}
