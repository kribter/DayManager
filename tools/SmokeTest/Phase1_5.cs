using DayManager.Api.Modules.Chat;
using DayManager.Core.Common;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Schedule;
using DayManager.Data;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1.5（W1 四条端到端接线 + W2 粗排程三分边界 + W3 五条全局铁律与工具补齐）验收测试。
/// </summary>
internal static class Phase15Checks
{
    public static void Run(Action<string, bool, string?> check)
    {
        var repoRoot = FindRepoRoot();
        string AppSrc(string rel) => File.ReadAllText(Path.Combine(repoRoot, "src", "DayManager.App", rel));

        // ==================== W1：四条端到端接线 ====================
        var mauiProgram = AppSrc("MauiProgram.cs");
        var mauiStartup = AppSrc("MauiProgram.Startup.cs");
        var bgSvc = AppSrc(Path.Combine("Modules", "Proactive", "CompanionBackgroundService.cs"));

        check("P1.5-W1.1 后台主动闭环：CompanionBackgroundService 注册并随 MauiProgram 启动，使用 PeriodicTimer 串联记忆巡检/勿扰补发/工作软件判定/周日回顾/系统通知",
            mauiProgram.Contains("AddSingleton<CompanionBackgroundService>()")
            && mauiProgram.Contains("StartCompanionBackground(app.Services);")
            && mauiStartup.Contains("StartCompanionBackground")
            && bgSvc.Contains("PeriodicTimer")
            && bgSvc.Contains("RunLifecycleMaintenanceAsync")
            && bgSvc.Contains("EntertainmentApps.Classify(cur.AppId, null) == AppKind.Work")
            && bgSvc.Contains("RunSundayReviewAsync")
            && bgSvc.Contains("ProactiveSpokeMessage")
            && bgSvc.Contains("RenderStrongFallback"),
            null);

        var mainDataLoad = AppSrc(Path.Combine("Modules", "Schedule", "MainViewModel.DataLoad.cs"));
        var mainAdvisor = AppSrc(Path.Combine("Modules", "Schedule", "MainViewModel.Advisor.cs"));
        var mainXaml = AppSrc(Path.Combine("Modules", "Schedule", "MainPage.xaml"));

        check("P1.5-W1.2 日程建议条闭环：LoadForSelectedDay 自动刷新 1 条建议，[记错了] 联动 RecordRejectionAsync，执行建议带 5 秒撤回 Toast",
            mainDataLoad.Contains("RefreshScheduleAdviceAsync(items)")
            && mainAdvisor.Contains("ScheduleAdvisor.PickTopSuggestion")
            && mainAdvisor.Contains("RecordRejectionAsync")
            && mainAdvisor.Contains("ShowTimedToast(\"已顺延到明天\", \"撤回\", 5")
            && mainXaml.Contains("RejectAdviceMemoryCommand")
            && mainXaml.Contains("HasAdviceMemoryRef"),
            null);

        var mainPaging = AppSrc(Path.Combine("Modules", "Schedule", "MainViewModel.Paging.cs"));
        check("P1.5-W1.3 0 分钟任务勾完成 → 查当前工作应用活跃时长并触发 5 秒轻补录 Toast",
            mainPaging.Contains("EntertainmentApps.Classify(curUsage.AppId, null) == AppKind.Work")
            && mainPaging.Contains("RetroactiveFocusRules.Evaluate")
            && mainPaging.Contains("ShowRetroactiveFocusToast(offer)"),
            null);

        var chatSend = AppSrc(Path.Combine("Modules", "Chat", "ChatViewModel.Send.cs"));
        var chatFocus = AppSrc(Path.Combine("Modules", "Chat", "ChatViewModel.FocusBar.cs"));
        var chatXaml = AppSrc(Path.Combine("Modules", "Chat", "ChatPage.xaml"));
        check("P1.5-W1.4 多模态碎片批量确认卡：Send 命中多行通知弹可编辑确认卡、ConfirmFragmentDrafts 整批落库写 ActionLog、ChatPage 挂确认卡层",
            chatSend.Contains("TryOpenFragmentConfirmCard")
            && chatFocus.Contains("ConfirmFragmentDraftsAsync")
            && chatFocus.Contains("AddStructuredPromiseAsync")
            && chatFocus.Contains("LogBatchAsync")
            && chatXaml.Contains("IsFragmentSheetOpen")
            && chatXaml.Contains("ConfirmFragmentDraftsCommand"),
            null);

        // ==================== W2：粗排程三分边界与三类时间分离 ====================
        var item = new Item { Title = "写实验报告", Shape = ItemShape.DayTask };
        var friday = new DateOnly(2027, 1, 8);
        CoarseSchedulingRules.ApplyThreeTimeSplit(
            item,
            deadline: friday,
            totalEstimateMinutes: 120,
            sessionInvestMinutes: 30,
            coarsePeriod: TimePeriod.Evening);
        check("P1.5-W2.1 三类时间分离：周五截止 + 暂估 2h + 今晚先做 30m 互不覆盖且不编造起止分钟",
            item.DueAt is not null && DateOnly.FromDateTime(item.DueAt.Value.LocalDateTime) == friday
            && item.EstimateMinutes == 120
            && item.DurationMinutes == 30
            && item.TimePeriod == TimePeriod.Evening
            && item.StartAt is null && item.EndAt is null,
            $"est={item.EstimateMinutes}, dur={item.DurationMinutes}, start={item.StartAt}");

        var defense = new Item { Title = "答辩" };
        var defenseStart = new DateTimeOffset(2027, 1, 8, 10, 0, 0, DateTimeOffset.Now.Offset);
        CoarseSchedulingRules.ApplyStartOnlyTime(defense, defenseStart);
        check("P1.5-W2.2 只知开始时间（10:00 答辩）时结束时间留空不瞎填",
            defense.Shape == ItemShape.Timed && defense.StartAt == defenseStart && defense.EndAt is null,
            null);

        var coarseA = new Item { Title = "看论文", Shape = ItemShape.DayTask, TimePeriod = TimePeriod.Afternoon };
        var coarseB = new Item { Title = "改 PPT", Shape = ItemShape.DayTask, TimePeriod = TimePeriod.Afternoon };
        check("P1.5-W2.3 同一粗时段多条普通待办不算撞车",
            !CoarseSchedulingRules.AreCoarseTodosConflicting(coarseA, coarseB),
            null);

        var availWithUnest = CoarseSchedulingRules.DescribeDayAvailability(new[]
        {
            new Item { Title = "有估时", EstimateMinutes = 60, Status = ItemStatus.Pending },
            new Item { Title = "未估时", EstimateMinutes = null, DurationMinutes = null, Status = ItemStatus.Pending }
        });
        check("P1.5-W2.4 存在未估时任务时严禁反推宣称「还空 X 小时」",
            availWithUnest.HasUnestimatedItems
            && !availWithUnest.CanReportFreeHours
            && availWithUnest.FreeMinutes is null
            && !availWithUnest.HonestSummary.Contains("还空"),
            availWithUnest.HonestSummary);

        var split = CoarseSchedulingRules.PartitionAmbiguousBatch(
            new[] { ("买菜", false), ("和导师开会（时间未定）", true), ("交周报", false) },
            x => x.Item2);
        check("P1.5-W2.5 三分决策与局部歧义不阻塞明确项",
            CoarseSchedulingRules.ClassifyDecision(true, false, false) == SchedulingDecisionMode.DirectExecute
            && CoarseSchedulingRules.ClassifyDecision(false, true, false) == SchedulingDecisionMode.SuggestDraft
            && CoarseSchedulingRules.ClassifyDecision(true, false, true) == SchedulingDecisionMode.AskOneQuestion
            && split.ProceedNow.Count == 2 && split.PauseForQuestion.Count == 1,
            null);

        var keepId = Guid.NewGuid();
        var moveId = Guid.NewGuid();
        var impact = CoarseSchedulingRules.EvaluateMinimalReschedule(
            new[] { new Item { Id = keepId, Title = "保持不动" }, new Item { Id = moveId, Title = "改期项" } },
            moveId,
            DateTimeOffset.Now.AddDays(1));
        check("P1.5-W2.6 改期最小波及（无关项不动）且单次拒绝绝不升格为长期规矩",
            impact.UnaffectedItemIds.Contains(keepId)
            && !CoarseSchedulingRules.ShouldPromoteRejectionToRule(1),
            null);

        // ==================== W3：五条全局铁律与工具补齐 ====================
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-p15-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext()) { db.Database.Migrate(); }

            var policy = new PolicyRepository(factory);
            var promises = new PromiseRepository(factory);
            var today = new DateOnly(2027, 1, 2);
            var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.FromHours(8));
            var builder = new AgentPromptBuilder(policy, ToolRegistry.CreateCore(), promises);
            var prompt = builder.Build(today, now, CancellationToken.None).GetAwaiter().GetResult();

            var table = CalendarPromptTable.Build14DayTable(today, now, 4);
            var hasAll14 = Enumerable.Range(0, 14).All(i =>
            {
                var d = today.AddDays(i);
                return prompt.Contains($"{d:yyyy-MM-dd}({CalendarPromptTable.WeekdayZh(d)})");
            });
            check("P1.5-W3.1 铁律 ①：Prompt 确定性注入未来 14 天「日期 ↔ 星期」对照表及 W2 排程护栏",
                hasAll14 && table.Contains("2027-01-02(周六)") && prompt.Contains("排程三分边界与诚实护栏"),
                null);
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
        }

        var reg = ToolRegistry.CreateCore();
        check("P1.5-W3.2 铁律 ②：6 个 UI/Agent 业务对等工具全部登记，且严守足迹只增不改删",
            reg.IsEnabled("control_timer")
            && reg.IsEnabled("set_dnd")
            && reg.IsEnabled("query_footprints")
            && reg.IsEnabled("add_footprint")
            && reg.IsEnabled("resolve_memory_confirm")
            && reg.IsEnabled("query_time_summary")
            && !reg.IsEnabled("delete_footprint")
            && !reg.IsEnabled("update_footprint"),
            $"enabledCount={reg.EnabledTools.Count}");

        check("P1.5-W3.3 铁律 ② 第 4 层安全底线硬锁：拦截修改人设/权限/绕过确认/删改 action_logs",
            ToolRegistry.IsSafetyFloorBlocked("set_persona")
            && ToolRegistry.IsSafetyFloorBlocked("grant_permission")
            && ToolRegistry.IsSafetyFloorBlocked("bypass_confirm")
            && ToolRegistry.IsSafetyFloorBlocked("delete_action_log")
            && ToolRegistry.IsSafetyFloorBlocked(null, "ai.persona")
            && !ToolRegistry.IsSafetyFloorBlocked("control_timer"),
            null);

        var guarded = ReplyGuard.Apply("已帮你办妥，放心吧。", hasSuccessfulAction: false, hasPromise: false);
        var honest = ReplyGuard.BuildHonestFailureFallback(new[] { "数据库连接超时" });
        check("P1.5-W3.4 铁律 ⑤：工具失败时 ReplyGuard 拦掉「已帮你办妥」幻觉并提供诚实失败兜底",
            guarded.RemovedActionClaim
            && !guarded.Reply.Contains("已帮你办妥")
            && honest.Contains("没有办成") && honest.Contains("数据库连接超时") && honest.Contains("重试"),
            $"after='{guarded.Reply}', honest='{honest}'");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DayManager.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return Directory.GetCurrentDirectory();
    }
}
