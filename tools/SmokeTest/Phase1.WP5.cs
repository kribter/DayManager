using DayManager.Api.Modules.Proactive;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Achievements;
using DayManager.Core.Modules.Goals;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Chat;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1 · WP5（目标动态拆解与「足迹」周日自动写入 + 整批撤回）验收测试。
/// </summary>
internal static class Phase1WP5
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp5-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            // 1. 目标动态拆解：小事直接拆 2-4 条普通日程；跨多天大事提议升级为目标（3-5 站路标）
            var smallAdvice = GoalSplitRules.EvaluateSplit("买生日礼物并包装", estimatedTotalMinutes: 60, spanDays: 1);
            var bigAdvice = GoalSplitRules.EvaluateSplit("完成毕业设计开题报告", estimatedTotalMinutes: 600, spanDays: 14);
            check("WP5 动态拆解：小事拆 2-4 条普通日程，跨多天大事提议升级为目标（3-5 站路标）",
                smallAdvice.Strategy == SplitStrategy.DirectSubTasks && smallAdvice.SuggestedMinSteps == 2 && smallAdvice.SuggestedMaxSteps == 4
                && bigAdvice.Strategy == SplitStrategy.ProposeUpgradeToGoal && bigAdvice.SuggestedMinSteps == 3 && bigAdvice.SuggestedMaxSteps == 5,
                $"small={smallAdvice.Strategy}, big={bigAdvice.Strategy}");

            // 2. 周日回顾自动写入「足迹」+ AI 角标 + 对话气泡整批撤回还原
            var achRepo = new AchievementRepository(factory);
            var chatRepo = new ChatRepository(factory);
            var logRepo = new ActionLogRepository(factory);
            var reviewSvc = new SundayReviewService(achRepo, chatRepo, logRepo);

            var now = DateTimeOffset.Now;
            var weekItems = new List<Item>
            {
                new() { Id = Guid.NewGuid(), Title = "投出毕业论文初稿", Status = ItemStatus.Done, Priority = Priority.High, ActualMinutes = 120, CompletedAt = now.AddDays(-2) },
                new() { Id = Guid.NewGuid(), Title = "取快递", Status = ItemStatus.Done, ActualMinutes = 5, CompletedAt = now.AddDays(-1) } // 琐事应排除
            };
            var weekMsgs = new List<ChatMessage>
            {
                new() { Role = ChatMessage.RoleUser, Text = "周六和朋友去海边看日落了", CreatedAt = now.AddDays(-1) }
            };

            var reviewRes = reviewSvc.RunWeeklyReviewAsync(weekItems, weekMsgs).GetAwaiter().GetResult();
            var stored = achRepo.GetRecentAsync(20).GetAwaiter().GetResult();
            check("WP5 周日回顾自动写入做成的事 + 非例行生活时刻（排除取快递琐事），带 AI 角标与 BatchId",
                reviewRes.Triggered
                && reviewRes.FootprintsAdded == 2
                && reviewRes.BatchId is not null
                && stored.Count == 2
                && stored.All(a => a.IsAiGenerated && a.AiBadgeText == "AI")
                && !stored.Any(a => a.Title.Contains("取快递")),
                $"added={reviewRes.FootprintsAdded}, stored={stored.Count}");

            // 点击对话气泡下 [撤回] 整批还原
            var undoRes = logRepo.UndoBatchAsync(reviewRes.BatchId!.Value).GetAwaiter().GetResult();
            var storedAfterUndo = achRepo.GetRecentAsync(20).GetAwaiter().GetResult();
            check("WP5 周日回顾自动写入的足迹可通过气泡下 [撤回] 整批还原",
                undoRes.Success && undoRes.UndoneCount == 2 && storedAfterUndo.Count == 0,
                $"undo={undoRes.Message}, remaining={storedAfterUndo.Count}");

            // 3. 仅生活非例行记录（如看电影/去海边）的一周，周日回顾仍能正常触发并记入足迹
            var lifeOnlyMsgs = new List<ChatMessage>
            {
                new() { Role = ChatMessage.RoleUser, Text = "周末去电影院看电影了", CreatedAt = now }
            };
            var lifeRes = reviewSvc.RunWeeklyReviewAsync(Array.Empty<Item>(), lifeOnlyMsgs).GetAwaiter().GetResult();
            check("WP5 仅生活非例行记录的一周仍能触发周日回顾并记入足迹",
                lifeRes.Triggered && lifeRes.FootprintsAdded == 1,
                $"lifeAdded={lifeRes.FootprintsAdded}");

            // 4. 无进展且无非例行体验的一周不硬凑数
            var trivialMsgs = new List<ChatMessage>
            {
                new() { Role = ChatMessage.RoleUser, Text = "今天买菜做饭取快递", CreatedAt = now }
            };
            var emptyRes = reviewSvc.RunWeeklyReviewAsync(Array.Empty<Item>(), trivialMsgs).GetAwaiter().GetResult();
            check("WP5 无进展与非例行体验的一周不硬凑数",
                !emptyRes.Triggered && emptyRes.FootprintsAdded == 0, null);

            // 5. AI 对足迹只增不改删红线
            check("WP5 AI 对足迹只增不改删红线",
                !FootprintRules.CanAiModifyOrDelete(new Achievement { Title = "测试" }), null);

            // 6. 源码守卫：目标下一段勾完成后出 5 秒轻提示 + 我页露出足迹卡片
            var root = FindSrcRoot();
            var pagingSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
            var mePageSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Memory", "MePage.xaml"));
            check("WP5 目标下一段勾完成后出 5 秒轻提示可一键排下一段",
                pagingSrc.Contains("BuildNextStepCompletedToast") && pagingSrc.Contains("ShowTimedToast"), null);
            check("WP5 我页已重新露出足迹卡片（含 ＋ 记一笔 与 AI 角标）",
                mePageSrc.Contains("Text=\"足迹\"") && mePageSrc.Contains("AddFootprintCommand") && mePageSrc.Contains("Achievement.IsAiGenerated"), null);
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
