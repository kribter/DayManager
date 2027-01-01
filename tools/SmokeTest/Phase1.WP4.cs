using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Timer;
using DayManager.Data;
using DayManager.Data.Modules.Schedule;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Phase 1 · WP4（日程粗排、逾期与重复流转、5 类安静日程建议与零摩擦计时/补录）验收测试。
/// </summary>
internal static class Phase1WP4
{
    public static void Run(Action<string, bool, string?> check)
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-wp4-{Guid.NewGuid():N}.db");
        try
        {
            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext())
            {
                db.Database.Migrate();
            }

            var day = new DateOnly(2027, 1, 6); // 2027-01-06 是周三
            var tz = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2027, 1, 6, 10, 0, 0));

            // 1. 粗时段常量与解析
            check("WP4 粗时段区间（上午 08-12 / 下午 13-18 / 晚上 18-23）与解析一致",
                TimePeriodRules.Parse("上午") == TimePeriod.Morning
                && TimePeriodRules.Parse("afternoon") == TimePeriod.Afternoon
                && TimePeriodRules.Parse("晚上") == TimePeriod.Evening
                && TimePeriodRules.RangeOf(TimePeriod.Morning) == (new TimeOnly(8, 0), new TimeOnly(12, 0))
                && TimePeriodRules.RangeOf(TimePeriod.Afternoon) == (new TimeOnly(13, 0), new TimeOnly(18, 0))
                && TimePeriodRules.RangeOf(TimePeriod.Evening) == (new TimeOnly(18, 0), new TimeOnly(23, 0)),
                null);

            // 2. 5 类日程建议全部在 Core 命中且 PickTopSuggestion 最多只返回 1 条
            // ① 精确时刻冲突
            var t1 = new Item { Title = "组会", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 6, 14, 0, 0, tz), DurationMinutes = 60 };
            var t2 = new Item { Title = "面试", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 6, 14, 30, 0, tz), DurationMinutes = 45 };
            var a1 = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { t1, t2 }, Array.Empty<AiMemory>()));
            check("WP4 建议①：精确时刻冲突命中", a1 is not null && a1.Kind == ScheduleAdviceKind.TimeConflict, $"got {a1}");

            // ② 排太多：只统计已填估时子集 >= 每日余量 × 1.25（8h=480m, 1.25x=600m）
            var heavy1 = new Item { Title = "大作业A", EstimateMinutes = 360 };
            var heavy2 = new Item { Title = "大作业B", EstimateMinutes = 260 };
            var unest = new Item { Title = "无估时项", EstimateMinutes = null };
            var a2 = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { heavy1, heavy2, unest }, Array.Empty<AiMemory>(), DailyCapacityMinutes: 480));
            check("WP4 建议②：已填估时子集 ≥ 每日余量×1.25 命中", a2 is not null && a2.Kind == ScheduleAdviceKind.Overloaded, $"got {a2}");

            // ③ 与有效常驻/阶段记忆不符（且待确认记忆不参与约束！）
            var activeMem = new AiMemory { Id = Guid.NewGuid(), Content = "周三上午满课", Category = MemoryCategory.Preference, Lifecycle = MemoryLifecycle.Phase };
            var needsConfirmMem = new AiMemory { Id = Guid.NewGuid(), Content = "周三上午满课", Category = MemoryCategory.Preference, Lifecycle = MemoryLifecycle.NeedsConfirm };
            var morningTask = new Item { Title = "写论文", TimePeriod = TimePeriod.Morning };

            var a3Active = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { morningTask }, new[] { activeMem }));
            var a3Suppressed = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { morningTask }, new[] { needsConfirmMem }));
            check("WP4 建议③：有效常驻/阶段记忆命中冲突并携带 MemoryId，待确认记忆不触发约束",
                a3Active is not null && a3Active.Kind == ScheduleAdviceKind.MemoryMismatch && a3Active.RelatedMemoryId == activeMem.Id
                && a3Suppressed is null,
                $"active={a3Active}, suppressed={a3Suppressed}");

            // ④ 太晚：精确时刻日程结束晚于一般作息 23:00 超过 30 分钟
            var lateItem = new Item { Title = "深夜电话会", Shape = ItemShape.Timed, StartAt = new DateTimeOffset(2027, 1, 6, 23, 0, 0, tz), DurationMinutes = 45 };
            var a4 = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { lateItem }, Array.Empty<AiMemory>()));
            check("WP4 建议④：精确日程结束晚于一般作息 30 分钟以上命中", a4 is not null && a4.Kind == ScheduleAdviceKind.TooLate, $"got {a4}");

            // ⑤ 熬夜主动减负：昨晚活跃超过一般作息结束 >90m 且今天有不紧急待办
            var normalTodo = new Item { Title = "整理笔记", Priority = Priority.Normal };
            var a5 = ScheduleAdvisor.PickTopSuggestion(new ScheduleAdviceContext(day, new[] { normalTodo }, Array.Empty<AiMemory>(), LastNightLateMinutes: 105));
            check("WP4 建议⑤：昨晚熬夜 >90m 且有不紧急待办命中减负提议", a5 is not null && a5.Kind == ScheduleAdviceKind.LateNightRelief, $"got {a5}");

            // 3. 逾期与重复流转：昨天未完普通待办今日进逾期折叠区；重复事项漏做直接跳过不堆积
            var overdueNormal = new Item
            {
                Title = "昨天没写完的报告",
                Shape = ItemShape.DayTask,
                CompletionMode = CompletionMode.Once,
                StartAt = new DateTimeOffset(2027, 1, 5, 0, 0, 0, tz),
                Status = ItemStatus.Pending
            };
            var missedRepeat = new Item
            {
                Title = "每天背单词",
                Shape = ItemShape.DayTask,
                CompletionMode = CompletionMode.PerOccurrence,
                StartAt = new DateTimeOffset(2027, 1, 5, 0, 0, 0, tz),
                Status = ItemStatus.Pending
            };
            var (todayPart, overduePart) = ScheduleAdvisor.PartitionTodayAndOverdue(new[] { overdueNormal, missedRepeat }, day);
            check("WP4 普通待办逾期进折叠区，重复事项漏做直接跳过不堆积",
                overduePart.Count == 1 && overduePart[0].Title == "昨天没写完的报告" && todayPart.Count == 0,
                $"today={todayPart.Count}, overdue={overduePart.Count}");

            // 4. 重复事项修改单次不污染母版（仅本次 vs 以后全部）
            var itemRepo = new ItemRepository(factory);
            var parent = itemRepo.AddAsync("每天背单词", new DateTimeOffset(2027, 1, 1, 8, 0, 0, tz), null,
                shape: ItemShape.Timed, completionMode: CompletionMode.PerOccurrence, verdictMode: VerdictMode.Judged,
                rrule: RepeatRule.Daily).GetAwaiter().GetResult();
            var child = itemRepo.AddAsync("每天背单词", new DateTimeOffset(2027, 1, 6, 8, 0, 0, tz), null,
                shape: ItemShape.Timed, completionMode: CompletionMode.PerOccurrence, verdictMode: VerdictMode.Judged).GetAwaiter().GetResult();
            using (var db = factory.CreateDbContext())
            {
                var c = db.Items.First(x => x.Id == child.Id);
                c.RecurrenceParentId = parent.Id;
                db.SaveChanges();
            }

            itemRepo.UpdateRecurrenceScopeAsync(child.Id, applyToFuture: false, newTitle: "今天多背 50 个", newPeriod: TimePeriod.Evening).GetAwaiter().GetResult();
            var parentAfterSingle = itemRepo.GetByIdAsync(parent.Id).GetAwaiter().GetResult();
            var childAfterSingle = itemRepo.GetByIdAsync(child.Id).GetAwaiter().GetResult();
            check("WP4 修改重复事项「仅本次」不污染后续母版",
                parentAfterSingle?.Title == "每天背单词" && childAfterSingle?.Title == "今天多背 50 个" && childAfterSingle.TimePeriod == TimePeriod.Evening,
                null);

            itemRepo.UpdateRecurrenceScopeAsync(child.Id, applyToFuture: true, newTitle: "每天背 100 个单词").GetAwaiter().GetResult();
            var parentAfterAll = itemRepo.GetByIdAsync(parent.Id).GetAwaiter().GetResult();
            check("WP4 修改重复事项「以后全部」同步更新母版",
                parentAfterAll?.Title == "每天背 100 个单词", null);

            // 5. 零摩擦计时与补录：0 分钟任务勾完成在有连续工作活跃时出 5 秒 Toast；已计时任务不弹
            var zeroTask = new Item { Id = Guid.NewGuid(), Title = "写实验报告", ActualMinutes = 0 };
            var now = DateTimeOffset.Now;
            var offer = RetroactiveFocusRules.Evaluate(zeroTask, recentContinuousWorkMinutes: 45, recentWorkEndedAt: now.AddMinutes(-3), now: now);
            var timedTask = new Item { Id = Guid.NewGuid(), Title = "已计时任务", ActualMinutes = 20 };
            var noOffer = RetroactiveFocusRules.Evaluate(timedTask, recentContinuousWorkMinutes: 45, recentWorkEndedAt: now.AddMinutes(-3), now: now);
            check("WP4 0 分钟任务勾完成且有连续工作活跃 → 出 5 秒补录 Toast；已计时任务不重复弹",
                offer is not null && offer.SuggestedMinutes == 45 && offer.AutoDismissSeconds == 5 && noOffer is null,
                $"offer={offer}");

            // 6. 源码守卫：EndFocusAsync 暂停计时无弹窗
            var root = FindSrcRoot();
            var focusSrc = File.ReadAllText(Path.Combine(root, "DayManager.App", "Modules", "Schedule", "MainViewModel.Focus.cs"));
            var endIdx = focusSrc.IndexOf("private async Task EndFocusAsync", StringComparison.Ordinal);
            var endBody = endIdx >= 0 ? focusSrc.Substring(endIdx, Math.Min(500, focusSrc.Length - endIdx)) : "";
            check("WP4 零摩擦暂停：EndFocusAsync 立刻暂停结算，不再弹窗逼填停在哪",
                endIdx >= 0 && !endBody.Contains("PromptProgressAsync"), null);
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
