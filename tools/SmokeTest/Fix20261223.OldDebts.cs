// 2026-12-23 · old-debts 包：清 12-20 复审 P2-6「旧账」+ Q1 旧入口 + 「它记的你」旧词注释。
//
// 覆盖（第 98 节，由 Program.cs 调用 Fix20261223OldDebts.Run(Check)）：
//   A. ItemSnapshot 补 RRule / RecurrenceParentId / ExDates：改重复规则、改排除日期后撤销能还原；
//      旧日志（AfterJson/BeforeJson 没有这三个键）仍能正常撤销、不误报冲突、不把重复规则抹成 null。
//   B. 改期清提醒状态：AI update_item（日期/时间/截止）、界面 SaveScheduleAsync、到点没动 RescheduleAsync、
//      改截止 SetDeadlineAsync 都清掉 proactive.before.<id> 与 proactive.before.delay.<id>；
//      只改标题 / 只改结束时刻 / 原样重存不误清；BeforeReminderRules 旧边界不回归。
//   C. query_items status=skipped / abandoned：单日 / 日期范围 / 关键词（含关键词+日期）都能查到被藏起来的条目；
//      普通状态（pending / done）与不带 status 的查询口径不变。
//   D. 旧入口与旧文案/旧注释：FocusSessionService.StartAsync 走 EnsureCounting 开表（12-23 接回计时）、
//      FocusSession.EndAsync 不再反向开表、WindowsTray 托盘文案、AgentService.Helpers / MauiProgram / TimePage
//      里「它记的你」清零，及关键接线源码断言。
//
// 只引用 Api + Data + Core（不引用 App 类型）；App 侧用源码断言。临时库在 Path.GetTempPath()，不碰真库。

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Common;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261223OldDebts
{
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

    /// <summary>读源码并去掉注释：负向断言（「不再包含 …」）不能被注释里的旧代码/说明文字误导。</summary>
    private static string ReadSource(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        if (!File.Exists(full))
        {
            return string.Empty;
        }

        var code = File.ReadAllText(full);
        code = Regex.Replace(code, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        code = Regex.Replace(code, @"(?m)//.*$", string.Empty);
        return code;
    }

    private static string ReadRaw(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        return File.Exists(full) ? File.ReadAllText(full) : string.Empty;
    }

    private static string Json(Item item) => JsonSerializer.Serialize(ItemSnapshot.From(item));
    private static string Json(ItemSnapshot snapshot) => JsonSerializer.Serialize(snapshot);

    /// <summary>把新快照 JSON 里的重复轴三个键摘掉，模拟「加字段之前写下的旧日志」。</summary>
    private static string StripRepeatFields(string json)
    {
        var obj = JsonNode.Parse(json)!.AsObject();
        obj.Remove("RRule");
        obj.Remove("RecurrenceParentId");
        obj.Remove("ExDates");
        return obj.ToJsonString();
    }

    private static DateOnly Day0 => new(2027, 3, 10);
    private static DateTimeOffset At(DateOnly d, int h, int m = 0) => new(d.ToDateTime(new TimeOnly(h, m)));
    private static TimeSpan T(int h, int m = 0) => new(h, m, 0);
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd");

    // 提醒键的格式取自 BeforeReminderService 的 BeforeKey / DelayKey（这里独立拼一遍，拼错就会红）。
    private static string ReminderBeforeKey(Guid id) => PolicyKeys.ProactiveBeforePrefix + id.ToString("N");
    private static string ReminderDelayKey(Guid id) => PolicyKeys.ProactiveBeforePrefix + "delay." + id.ToString("N");

    /// <summary>
    /// 直接调 AgentService 的私有 RunQueryItemsAsync（真查询、真输出），不构造整个 AgentService：
    /// 只给它塞 _items 一个依赖（未初始化对象 + 反射），免得被模型/提示词/记忆服务的构造变化牵连。
    /// </summary>
    private static async Task<string> RunQueryItemsAsync(
        ItemRepository items, IReadOnlyList<AiAction> queries, DateOnly today, int dayStartHour = 0)
    {
        var agent = (AgentService)RuntimeHelpers.GetUninitializedObject(typeof(AgentService));
        var itemsField = typeof(AgentService)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(f => f.FieldType == typeof(ItemRepository));
        itemsField.SetValue(agent, items);

        var method = typeof(AgentService)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(m => m.Name == "RunQueryItemsAsync");
        var task = (Task<string>)method.Invoke(agent, new object[] { queries, today, dayStartHour, CancellationToken.None })!;
        return await task;
    }

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        void C(string name, bool ok, string? detail = null) => check(name, ok, detail);

        var dbPath = Path.Combine(Path.GetTempPath(), $"dm-olddebts-{Guid.NewGuid():N}.db");
        var factory = new TempFactory(dbPath);

        try
        {
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
            }

            var repo = new ItemRepository(factory);
            var policy = new PolicyRepository(factory);
            var logs = new ActionLogRepository(factory);
            var tools = new ItemTools(factory, repo, logs, policy);

            async Task<Item?> Reload(Guid id) => await repo.GetByIdAsync(id);

            async Task Mutate(Guid id, Action<Item> change)
            {
                await using var db = factory.CreateDbContext();
                var e = await db.Items.FirstAsync(x => x.Id == id);
                change(e);
                await db.SaveChangesAsync();
            }

            var D0 = Day0;
            var D1 = D0.AddDays(1);
            var D2 = D0.AddDays(2);
            var D3 = D0.AddDays(3);

            // =====================================================================================
            // A. ItemSnapshot 补重复轴（RRule / RecurrenceParentId / ExDates）
            // =====================================================================================
            {
                // A0：From / ApplyTo 单测（直接对一个内存实体）。
                var parent0 = Guid.NewGuid();
                var snapA0 = ItemSnapshot.From(new Item
                {
                    Title = "A0",
                    CompletionMode = CompletionMode.PerOccurrence,
                    RRule = "FREQ=WEEKLY;BYDAY=MO,WE",
                    ExDates = "2027-01-01,2027-01-02",
                    RecurrenceParentId = parent0
                });
                var targetA0 = new Item { RRule = "FREQ=DAILY", ExDates = "别的", RecurrenceParentId = Guid.NewGuid() };
                snapA0.ApplyTo(targetA0);
                C("A0 ItemSnapshot.From/ApplyTo 带上 RRule / RecurrenceParentId / ExDates（写回时三样都还原）",
                    snapA0.RRule == "FREQ=WEEKLY;BYDAY=MO,WE" && snapA0.ExDates == "2027-01-01,2027-01-02"
                    && snapA0.RecurrenceParentId == parent0
                    && targetA0.RRule == "FREQ=WEEKLY;BYDAY=MO,WE" && targetA0.ExDates == "2027-01-01,2027-01-02"
                    && targetA0.RecurrenceParentId == parent0,
                    $"rrule={targetA0.RRule}; ex={targetA0.ExDates}; parent={targetA0.RecurrenceParentId}");
            }

            // A1：基线——「每天」条目（带排除日期 + 父指针）。
            // RecurrenceParentId 是指向 items 的外键：父指针必须指向真实存在的条目。
            var parentRepItem = await repo.AddToDayAsync("A-链上的前一天", D0.AddDays(-1), T(8, 0));
            var parentRep = parentRepItem.Id;
            var rep = await repo.AddToDayAsync("A-重复-每天", D0, T(8, 0),
                completionMode: CompletionMode.PerOccurrence, rrule: RepeatRule.Daily);
            await Mutate(rep.Id, e =>
            {
                e.ExDates = "2027-03-12,2027-03-13";
                e.RecurrenceParentId = parentRep;
            });
            var rep0 = (await Reload(rep.Id))!;
            var rep0Snap = ItemSnapshot.From(rep0);
            C("A1 基线：每天条目快照带出 RRule=FREQ=DAILY、ExDates、RecurrenceParentId",
                rep0Snap.RRule == RepeatRule.Daily && rep0Snap.ExDates == "2027-03-12,2027-03-13"
                && rep0Snap.RecurrenceParentId == parentRep,
                $"rrule={rep0Snap.RRule}; ex={rep0Snap.ExDates}; parent={rep0Snap.RecurrenceParentId}");

            // A2：把「每天」改成「一次」→ 撤销必须把 RRule / CompletionMode 还原。
            var afterStop = (await repo.SaveScheduleAsync(
                rep.Id, D0, T(8, 0), null, ItemShape.Timed, daily: false, rrule: null))!;
            C("A2 前置：改成一次后 RRule=null、CompletionMode=Once（重复确实被关掉了）",
                afterStop.RRule is null && afterStop.CompletionMode == CompletionMode.Once,
                $"rrule={afterStop.RRule}; mode={afterStop.CompletionMode}");
            var stopBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, rep.Id, Json(rep0), Json(afterStop))
            }, "A2 停止每天");
            var stopUndo = await logs.UndoBatchAsync(stopBatch);
            var afterStopUndo = (await Reload(rep.Id))!;
            C("A2 改重复规则后撤销：Success/无冲突，RRule 回 FREQ=DAILY、CompletionMode 回 PerOccurrence、ExDates/父指针/时刻不变",
                stopUndo.Success && stopUndo.UndoneCount == 1 && !stopUndo.HasConflicts
                && afterStopUndo.RRule == RepeatRule.Daily
                && afterStopUndo.CompletionMode == CompletionMode.PerOccurrence
                && afterStopUndo.ExDates == "2027-03-12,2027-03-13"
                && afterStopUndo.RecurrenceParentId == parentRep
                && afterStopUndo.StartAt?.ToLocalTime() == D0.ToDateTime(new TimeOnly(8, 0)),
                $"{stopUndo.Message}; rrule={afterStopUndo.RRule}; mode={afterStopUndo.CompletionMode}; ex={afterStopUndo.ExDates}");

            // A3：改排除日期 / 父指针 / 规则（直接改库模拟写入方）→ 撤销把三样都还原。
            var exBefore = (await Reload(rep.Id))!;
            var newParentItem = await repo.AddToDayAsync("A-链上的另一条", D0.AddDays(-2), T(8, 0));
            var newParent = newParentItem.Id;
            await Mutate(rep.Id, e =>
            {
                e.RRule = RepeatRule.Workdays;
                e.ExDates = "2027-03-20";
                e.RecurrenceParentId = newParent;
            });
            var exAfter = (await Reload(rep.Id))!;
            var exBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, rep.Id, Json(exBefore), Json(exAfter))
            }, "A3 改排除日期");
            var exUndo = await logs.UndoBatchAsync(exBatch);
            var exNow = (await Reload(rep.Id))!;
            C("A3 改排除日期/父指针/规则后撤销：ExDates 回旧值、RecurrenceParentId 回旧父、RRule 回 FREQ=DAILY，Success/无冲突",
                exUndo.Success && exUndo.UndoneCount == 1 && !exUndo.HasConflicts
                && exNow.ExDates == "2027-03-12,2027-03-13"
                && exNow.RecurrenceParentId == parentRep
                && exNow.RRule == RepeatRule.Daily,
                $"{exUndo.Message}; ex={exNow.ExDates}; parent={exNow.RecurrenceParentId}; rrule={exNow.RRule}");

            // A4：新日志的冲突检测要认重复轴——AI 改完规则后，又有人改了 ExDates → 撤销必须报冲突、不动数据。
            var cBeforeA4 = (await Reload(rep.Id))!;
            var cAfterA4 = (await repo.SaveScheduleAsync(
                rep.Id, D0, T(8, 0), null, ItemShape.Timed, daily: true, rrule: RepeatRule.Weekend))!;
            var cBatchA4 = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, rep.Id, Json(cBeforeA4), Json(cAfterA4))
            }, "A4 改成周末");
            await Mutate(rep.Id, e => e.ExDates = "2027-04-01");
            var cUndoA4 = await logs.UndoBatchAsync(cBatchA4);
            var cNowA4 = (await Reload(rep.Id))!;
            C("A4 新日志冲突检测认重复轴：AI 改成周末后 ExDates 又被改 → 撤销报冲突（UndoneCount=0）、RRule/ExDates 保持后来值",
                !cUndoA4.Success && cUndoA4.HasConflicts && cUndoA4.UndoneCount == 0
                && cNowA4.RRule == RepeatRule.Weekend && cNowA4.ExDates == "2027-04-01",
                $"{cUndoA4.Message}; rrule={cNowA4.RRule}; ex={cNowA4.ExDates}");

            // A5：旧日志兼容（加字段之前写下的 BeforeJson/AfterJson 没有三个新键）。
            //   ① 重复条目被改名：旧日志撤销后标题回来、RRule 不能被快照里的 null 抹掉，且不误报冲突。
            var legRep = await repo.AddToDayAsync("A-旧日志-重复", D0, T(7, 0),
                completionMode: CompletionMode.PerOccurrence, rrule: RepeatRule.Daily);
            var legRepBefore = (await Reload(legRep.Id))!;
            var legRepAfter = (await repo.RenameAsync(legRep.Id, "A-旧日志-重复-已改名"))!;
            var legRepBeforeOld = StripRepeatFields(Json(ItemSnapshot.From(legRepBefore)));
            var legRepAfterOld = StripRepeatFields(Json(ItemSnapshot.From(legRepAfter)));
            var legRepBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, legRep.Id, legRepBeforeOld, legRepAfterOld)
            }, "A5 旧日志-重复条目改名");
            var legRepUndo = await logs.UndoBatchAsync(legRepBatch);
            var legRepNow = (await Reload(legRep.Id))!;
            C("A5 旧日志（AfterJson 无重复字段）对重复条目：不误报冲突、撤销成功，标题回旧值，RRule/CompletionMode 保留（不被 null 覆盖）",
                !legRepAfterOld.Contains("RRule") && !legRepBeforeOld.Contains("RRule")
                && legRepUndo.Success && legRepUndo.UndoneCount == 1 && !legRepUndo.HasConflicts
                && legRepNow.Title == "A-旧日志-重复"
                && legRepNow.RRule == RepeatRule.Daily
                && legRepNow.CompletionMode == CompletionMode.PerOccurrence,
                $"{legRepUndo.Message}; title={legRepNow.Title}; rrule={legRepNow.RRule}; mode={legRepNow.CompletionMode}");

            //   ② 普通条目（重复字段全 null）：旧日志照常撤销。
            var legPlain = await repo.AddToDayAsync("A-旧日志-普通", D0, T(7, 30));
            var legPlainBefore = (await Reload(legPlain.Id))!;
            var legPlainAfter = (await repo.RenameAsync(legPlain.Id, "A-旧日志-普通-已改名"))!;
            var legPlainBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Update, legPlain.Id,
                    StripRepeatFields(Json(ItemSnapshot.From(legPlainBefore))),
                    StripRepeatFields(Json(ItemSnapshot.From(legPlainAfter))))
            }, "A5 旧日志-普通条目改名");
            var legPlainUndo = await logs.UndoBatchAsync(legPlainBatch);
            var legPlainNow = (await Reload(legPlain.Id))!;
            C("A5 旧日志（AfterJson 无重复字段）对普通条目：不误报冲突、撤销成功、标题回旧值、RRule=null",
                legPlainUndo.Success && legPlainUndo.UndoneCount == 1 && !legPlainUndo.HasConflicts
                && legPlainNow.Title == "A-旧日志-普通" && legPlainNow.RRule is null,
                $"{legPlainUndo.Message}; title={legPlainNow.Title}");

            // =====================================================================================
            // B. 改期清提醒状态（proactive.before.<id:N> 与 proactive.before.delay.<id:N>）
            // =====================================================================================
            async Task SeedReminderAsync(Guid id, string delay = "2027-03-11 09:40")
            {
                await policy.SetAsync(ReminderBeforeKey(id), "1", PolicySource.User);
                await policy.SetAsync(ReminderDelayKey(id), delay, PolicySource.User);
            }

            async Task<bool> HasBeforeAsync(Guid id) => await policy.GetRawAsync(ReminderBeforeKey(id)) == "1";
            async Task<bool> HasDelayAsync(Guid id) => !string.IsNullOrEmpty(await policy.GetRawAsync(ReminderDelayKey(id)));

            async Task<(ActionOutcome O, Item? I)> RunToolAsync(AiAction a)
            {
                var (outs, _) = await tools.ExecuteAsync(new[] { a }, "old-debts");
                return (outs[0], outs[0].Id is { } id ? await Reload(id) : null);
            }

            // 对照条目：别人的提醒键不能被误清。
            var ctrl = await repo.AddToDayAsync("B-对照-别动我的提醒", D1, T(10, 0));
            await SeedReminderAsync(ctrl.Id);

            // B1：AI update_item 只给 date → SaveScheduleAsync → 改到次日同一时刻，before/delay 都清掉。
            var uDate = await repo.AddToDayAsync("B1-AI改期", D1, T(10, 0));
            await SeedReminderAsync(uDate.Id);
            var (b1O, b1I) = await RunToolAsync(new AiAction { Op = "update_item", Id = uDate.Id, Date = Day(D2) });
            var b1Before = await HasBeforeAsync(uDate.Id);
            var b1Delay = await HasDelayAsync(uDate.Id);
            C("B1 AI update_item 改日期（SaveScheduleAsync 路径）：StartAt 到新日 10:00，before 与 delay 键都清掉；对照条目的键不动",
                b1O.Ok && b1I is not null && b1I.StartAt?.ToLocalTime() == D2.ToDateTime(new TimeOnly(10, 0))
                && !b1Before && !b1Delay && await HasBeforeAsync(ctrl.Id) && await HasDelayAsync(ctrl.Id),
                $"ok={b1O.Ok}; start={b1I?.StartAt?.ToLocalTime():O}; before={b1Before}; delay={b1Delay}");

            // 改期后「仍会提醒」：把清完键的真实状态喂给 BeforeReminderRules，新时间前 5 分钟应判 Before。
            var b1Decision = BeforeReminderRules.Decide(
                b1I!.Status, b1I.StartAt, At(D2, 9, 55), alreadyBefore: b1Before, delayAt: null);
            C("B1 改期后仍会提醒：新时间前 5 分钟 → Before(5)「还有 5 分钟开始」（旧行为 before=1 → None）",
                b1Decision.Kind == BeforeReminderDecisionKind.Before && b1Decision.Minutes == 5
                && BeforeReminderRules.BodyFor(b1Decision) == "还有 5 分钟开始",
                $"kind={b1Decision.Kind}; minutes={b1Decision.Minutes}");

            // B2：AI update_item 只给 time → 同日换时刻，两键清掉。
            var uTime = await repo.AddToDayAsync("B2-AI改时间", D1, T(10, 0));
            await SeedReminderAsync(uTime.Id);
            var (b2O, b2I) = await RunToolAsync(new AiAction { Op = "update_item", Id = uTime.Id, Time = "11:00" });
            C("B2 AI update_item 只给 time：StartAt 到 11:00，before 与 delay 键都清掉",
                b2O.Ok && b2I is not null && b2I.StartAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(11, 0))
                && !await HasBeforeAsync(uTime.Id) && !await HasDelayAsync(uTime.Id),
                $"ok={b2O.Ok}; start={b2I?.StartAt?.ToLocalTime():O}; before={await HasBeforeAsync(uTime.Id)}; delay={await HasDelayAsync(uTime.Id)}");

            // B3：AI update_item 把定时日程改成有时刻的截止（SetDeadlineWithTimeAsync 路径）→ StartAt 被清 → 两键清掉。
            var uDl = await repo.AddToDayAsync("B3-AI改成截止", D1, T(10, 0));
            await SeedReminderAsync(uDl.Id);
            var (b3O, b3I) = await RunToolAsync(new AiAction { Op = "update_item", Id = uDl.Id, DueDate = Day(D2), Time = "18:00" });
            C("B3 AI update_item 改成截止（SetDeadlineWithTimeAsync 路径）：变 DeadlineOnly D2 18:00、StartAt=null，before 与 delay 键都清掉",
                b3O.Ok && b3I is not null && b3I.Shape == ItemShape.DeadlineOnly && b3I.StartAt is null
                && b3I.DueAt?.ToLocalTime() == D2.ToDateTime(new TimeOnly(18, 0))
                && !await HasBeforeAsync(uDl.Id) && !await HasDelayAsync(uDl.Id),
                $"ok={b3O.Ok}; shape={b3I?.Shape}; due={b3I?.DueAt?.ToLocalTime():O}; before={await HasBeforeAsync(uDl.Id)}; delay={await HasDelayAsync(uDl.Id)}");

            // B4：界面「编辑弹窗保存」同一个入口 SaveScheduleAsync → 两键清掉。
            var uUi = await repo.AddToDayAsync("B4-界面改期", D1, T(10, 0));
            await SeedReminderAsync(uUi.Id);
            var uUiAfter = await repo.SaveScheduleAsync(uUi.Id, D2, T(9, 0), T(10, 0), ItemShape.Timed, false, null);
            C("B4 界面保存 SaveScheduleAsync 改到次日 09:00–10:00：before 与 delay 键都清掉",
                uUiAfter is not null && uUiAfter.StartAt?.ToLocalTime() == D2.ToDateTime(new TimeOnly(9, 0))
                && !await HasBeforeAsync(uUi.Id) && !await HasDelayAsync(uUi.Id),
                $"start={uUiAfter?.StartAt?.ToLocalTime():O}; before={await HasBeforeAsync(uUi.Id)}; delay={await HasDelayAsync(uUi.Id)}");

            // B5：到点没动「今晚补 / 明天」走 RescheduleAsync → 两键清掉。
            var uMiss = await repo.AddToDayAsync("B5-到点没动改期", D1, T(10, 0));
            await SeedReminderAsync(uMiss.Id);
            var uMissAfter = await repo.RescheduleAsync(uMiss.Id, D1, T(11, 30));
            C("B5 到点没动 RescheduleAsync 改到 11:30：before 与 delay 键都清掉",
                uMissAfter is not null && uMissAfter.StartAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(11, 30))
                && !await HasBeforeAsync(uMiss.Id) && !await HasDelayAsync(uMiss.Id),
                $"start={uMissAfter?.StartAt?.ToLocalTime():O}; before={await HasBeforeAsync(uMiss.Id)}; delay={await HasDelayAsync(uMiss.Id)}");

            // B6：改截止 SetDeadlineAsync（StartAt 被清）→ 两键清掉。
            var uSetDl = await repo.AddToDayAsync("B6-改截止", D1, T(10, 0));
            await SeedReminderAsync(uSetDl.Id);
            var uSetDlAfter = await repo.SetDeadlineAsync(uSetDl.Id, D2);
            C("B6 改截止 SetDeadlineAsync：StartAt=null、DueAt=D2 23:59:59.999，before 与 delay 键都清掉",
                uSetDlAfter is not null && uSetDlAfter.StartAt is null && uSetDlAfter.Shape == ItemShape.DeadlineOnly
                && uSetDlAfter.DueAt?.ToLocalTime() == D2.ToDateTime(new TimeOnly(23, 59, 59, 999))
                && !await HasBeforeAsync(uSetDl.Id) && !await HasDelayAsync(uSetDl.Id),
                $"start={uSetDlAfter?.StartAt}; before={await HasBeforeAsync(uSetDl.Id)}; delay={await HasDelayAsync(uSetDl.Id)}");

            // B7 负向：只改标题（AI 只走 UpdateDetailsAsync）→ 键保留（没改期不该清）。
            var uTitle = await repo.AddToDayAsync("B7-只改标题", D1, T(10, 0));
            await SeedReminderAsync(uTitle.Id);
            var (b7O, b7I) = await RunToolAsync(new AiAction { Op = "update_item", Id = uTitle.Id, Title = "B7-只改标题-改" });
            C("B7 只改标题不清提醒键：update_item(title) → 标题变、StartAt 不变、before 与 delay 仍保留",
                b7O.Ok && b7I is not null && b7I.Title == "B7-只改标题-改"
                && b7I.StartAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(10, 0))
                && await HasBeforeAsync(uTitle.Id) && await HasDelayAsync(uTitle.Id),
                $"title={b7I?.Title}; before={await HasBeforeAsync(uTitle.Id)}; delay={await HasDelayAsync(uTitle.Id)}");

            // B8 负向：只把结束时刻 11:00 → 12:00（StartAt 没动）→ 键保留（不该在补偿窗口里再响一次）。
            var uEnd = await repo.AddToDayAsync("B8-只改结束时刻", D1, T(10, 0), T(11, 0));
            await SeedReminderAsync(uEnd.Id);
            var uEndAfter = await repo.SaveScheduleAsync(uEnd.Id, D1, T(10, 0), T(12, 0), ItemShape.Timed, false, null);
            C("B8 只改结束时刻（StartAt 没动）不清提醒键：EndAt 到 12:00、before 与 delay 仍保留",
                uEndAfter is not null && uEndAfter.StartAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(10, 0))
                && uEndAfter.EndAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(12, 0))
                && await HasBeforeAsync(uEnd.Id) && await HasDelayAsync(uEnd.Id),
                $"end={uEndAfter?.EndAt?.ToLocalTime():O}; before={await HasBeforeAsync(uEnd.Id)}; delay={await HasDelayAsync(uEnd.Id)}");

            // B9 负向：原样重存（时刻没动）→ 键保留。
            var uSame = await repo.AddToDayAsync("B9-原样重存", D1, T(10, 0));
            await SeedReminderAsync(uSame.Id);
            var uSameAfter = await repo.SaveScheduleAsync(uSame.Id, D1, T(10, 0), null, ItemShape.Timed, false, null);
            C("B9 原样重存（StartAt/DueAt 没动）不清提醒键：before 与 delay 仍保留",
                uSameAfter is not null && uSameAfter.StartAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(10, 0))
                && await HasBeforeAsync(uSame.Id) && await HasDelayAsync(uSame.Id),
                $"before={await HasBeforeAsync(uSame.Id)}; delay={await HasDelayAsync(uSame.Id)}");

            // B10 负向：DeadlineOnly 上只给 repeat=none（AI 会走 SetDeadlineWithTimeAsync 原样重写截止时刻）→ 键保留。
            var uDlSameId = Guid.NewGuid();
            await using (var dbDl = factory.CreateDbContext())
            {
                dbDl.Items.Add(new Item
                {
                    Id = uDlSameId, Title = "B10-截止只改重复none", Kind = ItemKind.MustDo,
                    Shape = ItemShape.DeadlineOnly, CompletionMode = CompletionMode.Once,
                    StartAt = null, DueAt = At(D1, 18, 0), Status = ItemStatus.Pending,
                    CreatedAt = DateTimeOffset.Now, UpdatedAt = DateTimeOffset.Now
                });
                await dbDl.SaveChangesAsync();
            }
            await SeedReminderAsync(uDlSameId);
            var (b10O, b10I) = await RunToolAsync(new AiAction { Op = "update_item", Id = uDlSameId, Repeat = "none" });
            C("B10 DeadlineOnly 只给 repeat=none（SetDeadlineWithTimeAsync 原样重写同一 DueAt）不清提醒键：仍 DeadlineOnly 18:00、before 与 delay 保留",
                b10O.Ok && b10I is not null && b10I.Shape == ItemShape.DeadlineOnly
                && b10I.DueAt?.ToLocalTime() == D1.ToDateTime(new TimeOnly(18, 0))
                && await HasBeforeAsync(uDlSameId) && await HasDelayAsync(uDlSameId),
                $"ok={b10O.Ok}; due={b10I?.DueAt?.ToLocalTime():O}; before={await HasBeforeAsync(uDlSameId)}; delay={await HasDelayAsync(uDlSameId)}");

            // B11：对照条目最终还在（前面一串改期没误伤别的 id）。
            C("B11 对照条目的 before/delay 键全程未被动：仍是 before=1 且 delay 原值",
                await HasBeforeAsync(ctrl.Id)
                && await policy.GetRawAsync(ReminderDelayKey(ctrl.Id)) == "2027-03-11 09:40",
                $"before={await HasBeforeAsync(ctrl.Id)}; delay={await policy.GetRawAsync(ReminderDelayKey(ctrl.Id))}");

            // B12：BeforeReminderRules 旧行为不回归（纯函数边界，和 BeforeReminderService 无关）。
            var nowR = At(D1, 9, 50);
            var d10 = BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(10), nowR, alreadyBefore: false);
            var dDelayedFuture = BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(5), nowR,
                alreadyBefore: false, delayAt: nowR.AddMinutes(3));
            var dDelayedDue = BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(5), nowR,
                alreadyBefore: false, delayAt: nowR.AddMinutes(-1));
            var dCatchUp = BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(-2), nowR, alreadyBefore: false);
            var dTooLate = BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(-6), nowR, alreadyBefore: false);
            C("B12 BeforeReminderRules 旧行为不回归：前 10 分钟 → Before(10)「还有 10 分钟开始」；before=1 → None；delay 未到 → None",
                d10.Kind == BeforeReminderDecisionKind.Before && d10.Minutes == 10
                && BeforeReminderRules.BodyFor(d10) == "还有 10 分钟开始"
                && BeforeReminderRules.Decide(ItemStatus.Pending, nowR.AddMinutes(10), nowR, alreadyBefore: true) == BeforeReminderDecision.None
                && dDelayedFuture == BeforeReminderDecision.None,
                $"d10={d10.Kind}/{d10.Minutes}; delayedFuture={dDelayedFuture.Kind}");
            C("B12 BeforeReminderRules 旧行为不回归：delay 到点 → Delayed「推后到点了」；到点 2 分钟内 → CatchUp「到点了」；超 5 分钟 → None",
                dDelayedDue.Kind == BeforeReminderDecisionKind.Delayed
                && BeforeReminderRules.BodyFor(dDelayedDue) == "推后到点了"
                && dCatchUp.Kind == BeforeReminderDecisionKind.CatchUp
                && BeforeReminderRules.BodyFor(dCatchUp) == "到点了"
                && dTooLate == BeforeReminderDecision.None,
                $"delayedDue={dDelayedDue.Kind}; catchUp={dCatchUp.Kind}; tooLate={dTooLate.Kind}");
            C("B12 BeforeReminderRules 旧行为不回归：非 Pending（进行中/已完成/跳过/放弃）或无 StartAt → 一律 None",
                BeforeReminderRules.Decide(ItemStatus.InProgress, nowR.AddMinutes(5), nowR, false) == BeforeReminderDecision.None
                && BeforeReminderRules.Decide(ItemStatus.Done, nowR.AddMinutes(5), nowR, false) == BeforeReminderDecision.None
                && BeforeReminderRules.Decide(ItemStatus.Skipped, nowR.AddMinutes(5), nowR, false) == BeforeReminderDecision.None
                && BeforeReminderRules.Decide(ItemStatus.Abandoned, nowR.AddMinutes(5), nowR, false) == BeforeReminderDecision.None
                && BeforeReminderRules.Decide(ItemStatus.Pending, null, nowR, false) == BeforeReminderDecision.None);

            // =====================================================================================
            // C. query_items status=skipped / abandoned（含隐藏条目的查询）

            // 日期刻意与 A/B 段错开（2027-05），避免 B 段在 2027-03 建的条目混进 GetDayList 普通清单断言。
            var C0 = new DateOnly(2027, 5, 10);
            var C1 = C0.AddDays(1);
            var C2 = C0.AddDays(2);
            var C3 = C0.AddDays(3);
            // =====================================================================================
            async Task<Guid> AddHiddenAsync(string title, ItemStatus status,
                DateTimeOffset? startAt = null, DateTimeOffset? dueAt = null,
                DateTimeOffset? skippedAt = null, DateTimeOffset? abandonedAt = null, bool deleted = false)
            {
                var it = await repo.AddAsync(title, startAt, dueAt,
                    keepNoDueAt: dueAt is null,
                    shape: startAt is not null ? ItemShape.Timed : ItemShape.DayTask);
                await using var db = factory.CreateDbContext();
                var e = await db.Items.FirstAsync(x => x.Id == it.Id);
                e.Status = status;
                e.SkippedAt = skippedAt;
                e.AbandonedAt = abandonedAt;
                e.SkipReason = skippedAt is null ? null : "测试跳过";
                if (deleted)
                {
                    e.DeletedAt = DateTimeOffset.Now;
                }

                await db.SaveChangesAsync();
                return it.Id;
            }

            var sTimed = await AddHiddenAsync("旧账-已跳过的组会", ItemStatus.Skipped,
                startAt: At(C1, 9), skippedAt: At(C1, 8, 50));
            var sDue = await AddHiddenAsync("旧账-已跳过的交报告", ItemStatus.Skipped,
                dueAt: At(C2, 23, 59), skippedAt: At(C2, 20));
            var sOld = await AddHiddenAsync("旧账-范围外跳过的旧事", ItemStatus.Skipped,
                startAt: At(C0.AddDays(-5), 9), skippedAt: At(C0.AddDays(-5), 8, 50));
            var sDel = await AddHiddenAsync("旧账-已删除的跳过", ItemStatus.Skipped,
                startAt: At(C1, 12), skippedAt: At(C1, 11), deleted: true);
            var aTimed = await AddHiddenAsync("旧账-已放弃的健身", ItemStatus.Abandoned,
                startAt: At(C1, 18), abandonedAt: At(C1, 17));
            var aDue = await AddHiddenAsync("旧账-已放弃的整理", ItemStatus.Abandoned,
                dueAt: At(C2, 23, 59), abandonedAt: At(C3, 10));
            var aNoDate = await AddHiddenAsync("旧账-已放弃的零散事", ItemStatus.Abandoned,
                abandonedAt: At(C3, 11));
            var pKeep = await AddHiddenAsync("旧账-正常待办", ItemStatus.Pending, startAt: At(C1, 10));
            var dDone = await AddHiddenAsync("旧账-已完成的事", ItemStatus.Done, startAt: At(C1, 11));

            // ---- C1 仓储层：单日 / 范围 / 无日期窗口 / 软删 / 状态隔离 ----
            var rSkipD1 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, C1, C1, 0);
            C("C1 仓储 skipped 单日 C1：命中当天被藏起来的跳过项（旧 GetDayList 会藏掉它）；不含范围外/放弃/待办/已完成/软删",
                rSkipD1.Select(x => x.Id).SequenceEqual(new[] { sTimed }),
                string.Join(",", rSkipD1.Select(x => x.Title)));

            var rSkipD2 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, C2, C2, 0);
            C("C1 仓储 skipped 单日 C2：命中按 DueAt 落在 C2 的跳过项",
                rSkipD2.Select(x => x.Id).SequenceEqual(new[] { sDue }),
                string.Join(",", rSkipD2.Select(x => x.Title)));

            var rSkipRange = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, C1, C2, 0);
            C("C1 仓储 skipped 范围 C1~C2：命中 sTimed + sDue 两条（按 StartAt/DueAt 排序），不含范围外 sOld、软删 sDel",
                rSkipRange.Select(x => x.Id).SequenceEqual(new[] { sTimed, sDue }),
                string.Join(",", rSkipRange.Select(x => x.Title)));

            var rSkipAll = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, null, null, 0);
            C("C1 仓储 skipped 不限日期：命中全部未删跳过项（sTimed/sDue/sOld），软删 sDel 不出现",
                rSkipAll.Select(x => x.Id).OrderBy(x => x).SequenceEqual(new[] { sTimed, sDue, sOld }.OrderBy(x => x)),
                string.Join(",", rSkipAll.Select(x => x.Title)));

            var rAbD1 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Abandoned, C1, C1, 0);
            C("C1 仓储 abandoned 单日 C1：命中当天被永久藏起来的放弃项（aTimed），不含 C2/C3 的放弃项",
                rAbD1.Select(x => x.Id).SequenceEqual(new[] { aTimed }),
                string.Join(",", rAbD1.Select(x => x.Title)));

            var rAbD2 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Abandoned, C2, C2, 0);
            C("C1 仓储 abandoned 单日 C2：按 DueAt 命中 aDue",
                rAbD2.Select(x => x.Id).SequenceEqual(new[] { aDue }),
                string.Join(",", rAbD2.Select(x => x.Title)));

            var rAbD3 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Abandoned, C3, C3, 0);
            C("C1 仓储 abandoned 单日 C3：按 AbandonedAt 命中 aDue（C2 到期、C3 才放弃）与 aNoDate（无日期零散事）",
                rAbD3.Select(x => x.Id).SequenceEqual(new[] { aDue, aNoDate }),
                string.Join(",", rAbD3.Select(x => x.Title)));

            var rAbRange = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Abandoned, C1, C3, 0);
            C("C1 仓储 abandoned 范围 C1~C3：命中 aTimed + aDue + aNoDate 三条，不含 skipped/待办/已完成",
                rAbRange.Select(x => x.Id).SequenceEqual(new[] { aTimed, aDue, aNoDate }),
                string.Join(",", rAbRange.Select(x => x.Title)));

            var rAbAll = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Abandoned, null, null, 0);
            C("C1 仓储 abandoned 不限日期：命中 aTimed/aDue/aNoDate 三条",
                rAbAll.Select(x => x.Id).OrderBy(x => x).SequenceEqual(new[] { aTimed, aDue, aNoDate }.OrderBy(x => x)),
                string.Join(",", rAbAll.Select(x => x.Title)));

            // 日界 4 点：凌晨 03:00 跳过的事归前一天；0 点日界归自然日。
            var cB = C0.AddDays(-10);
            var sEarly = await AddHiddenAsync("旧账-凌晨跳过的日常", ItemStatus.Skipped,
                startAt: At(cB, 3), skippedAt: At(cB, 3));
            var rEarly4 = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, cB.AddDays(-1), cB.AddDays(-1), 4);
            var rEarly0Prev = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, cB.AddDays(-1), cB.AddDays(-1), 0);
            var rEarly0Day = await repo.GetItemsByStatusIncludingHiddenAsync(ItemStatus.Skipped, cB, cB, 0);
            C("C1 仓储按日界归属：D 日 03:00 跳过项，日界 4 点时属 D-1（命中）；日界 0 点时属 D（查 D-1 不命中、查 D 命中）",
                rEarly4.Any(x => x.Id == sEarly) && !rEarly0Prev.Any(x => x.Id == sEarly) && rEarly0Day.Any(x => x.Id == sEarly),
                $"h4={rEarly4.Count}; h0prev={rEarly0Prev.Count}; h0day={rEarly0Day.Count}");

            // ---- C2 真调 RunQueryItemsAsync：看模型实际拿到的文本 ----
            var text1 = await RunQueryItemsAsync(repo, new[]
            {
                new AiAction { Op = "query_items", Status = "skipped", Date = Day(C1) },
                new AiAction { Op = "query_items", Status = "skipped", Date = Day(C0), DateTo = Day(C2) },
                new AiAction { Op = "query_items", Status = "abandoned", Date = Day(C1) },
                new AiAction { Op = "query_items", Status = "abandoned", Date = Day(C0), DateTo = Day(C2) },
                new AiAction { Op = "query_items", Status = "skipped", Keyword = "组会" },
                new AiAction { Op = "query_items", Status = "abandoned", Keyword = "健身" },
                new AiAction { Op = "query_items", Status = "skipped", Date = Day(C1), Keyword = "组会" }
            }, C0);

            var headD1 = $"{C1:MM-dd}（{C1:dddd}）";
            var headD0D2 = $"{C0:MM-dd} ~ {C2:MM-dd}";
            C("C2 query_items status=skipped 单日：输出包含被藏起来的跳过项整行（id / 标题 / 今天跳过）",
                text1.Contains($"{headD1}，共 1 条：\n- id={sTimed}") && text1.Contains("旧账-已跳过的组会")
                && text1.Contains("| 今天跳过 |"),
                text1);
            C("C2 query_items status=skipped 日期范围：输出「C0 ~ C2，共 2 条」并按序含 sTimed、sDue",
                text1.Contains($"{headD0D2}，共 2 条：\n- id={sTimed}") && text1.Contains($"id={sDue}")
                && text1.Contains("旧账-已跳过的交报告"),
                null);
            C("C2 query_items status=abandoned 单日：输出包含被永久藏起来的放弃项（id / 标题 / 放弃）",
                text1.Contains($"{headD1}，共 1 条：\n- id={aTimed}") && text1.Contains("旧账-已放弃的健身")
                && text1.Contains("| 放弃 |"),
                null);
            C("C2 query_items status=abandoned 日期范围：输出「C0 ~ C2，共 2 条」并按序含 aTimed、aDue",
                text1.Contains($"{headD0D2}，共 2 条：\n- id={aTimed}") && text1.Contains($"id={aDue}")
                && text1.Contains("旧账-已放弃的整理"),
                null);
            C("C2 query_items status=skipped + 关键词（不带日期，跨全部日期）：输出「关键词「组会」，共 1 条」并命中 sTimed",
                text1.Contains($"关键词「组会」，共 1 条：\n- id={sTimed}"),
                null);
            C("C2 query_items status=abandoned + 关键词（不带日期）：输出「关键词「健身」，共 1 条」并命中 aTimed",
                text1.Contains($"关键词「健身」，共 1 条：\n- id={aTimed}"),
                null);
            C("C2 query_items status=skipped + 单日 + 关键词：输出单日「共 1 条」并命中 sTimed",
                text1.Contains($"{headD1}，共 1 条：\n- id={sTimed}") && text1.Contains("关键词「组会」"),
                null);
            C("C2 query_items 隐藏状态查询不混入：待办 pKeep / 已完成 dDone / 范围外 sOld / 软删 sDel 均不出现；七条查询都非空",
                !text1.Contains("旧账-正常待办") && !text1.Contains("旧账-已完成的事")
                && !text1.Contains("旧账-范围外跳过的旧事") && !text1.Contains("旧账-已删除的跳过")
                && !text1.Contains("没有符合条件的记录"),
                null);

            // 关键词 + 范围：只在范围里按关键词收敛（不把别的跳过项带出来）。
            var text2 = await RunQueryItemsAsync(repo, new[]
            {
                new AiAction { Op = "query_items", Status = "skipped", Date = Day(C0), DateTo = Day(C2), Keyword = "交报告" },
                new AiAction { Op = "query_items", Status = "done", Date = Day(C1) },
                new AiAction { Op = "query_items", Status = "pending", Date = Day(C1) }
            }, C0);
            C("C2 query_items status=skipped + 范围 + 关键词：输出「C0 ~ C2，共 1 条」只含 sDue（同范围的 sTimed 被关键词筛掉）",
                text2.Contains($"{headD0D2}，共 1 条：\n- id={sDue}")
                && !text2.Contains(sTimed.ToString()) && !text2.Contains("没有符合条件的记录"),
                text2);
            C("C2 普通状态口径不变：status=done 单日 → dDone；status=pending 单日 → pKeep（都仍走界面清单 GetDayList，各 1 条）",
                text2.Contains($"{headD1}，共 1 条：\n- id={dDone}")
                && text2.Contains($"{headD1}，共 1 条：\n- id={pKeep}"),
                text2);

            // 不带 status 的普通查询仍按界面口径藏起跳过/放弃（只有按 skipped/abandoned 筛才放宽）。
            var text3 = await RunQueryItemsAsync(repo, new[]
            {
                new AiAction { Op = "query_items", Date = Day(C1) }
            }, C0);
            C("C2 不带 status 的 query_items 口径不变（C1 仍藏掉当天跳过 sTimed 与放弃 aTimed，只出 pKeep/dDone）",
                text3.Contains("旧账-正常待办") && text3.Contains("旧账-已完成的事")
                && !text3.Contains("旧账-已跳过的组会") && !text3.Contains("旧账-已放弃的健身")
                && text3.Contains($"{headD1}，共 2 条："),
                text3);

            // 未知 status 仍提示并退回不按状态筛（选 C2+2 = 05-14：05-11 跳过的只回流到 05-12，这天清单为空）。
            var text4 = await RunQueryItemsAsync(repo, new[]
            {
                new AiAction { Op = "query_items", Status = "bogus", Date = Day(C2.AddDays(2)) }
            }, C0);
            C("C2 未知 status 行为不变：提示可选状态、不按状态筛（05-14 没有普通清单条目 → 没有符合条件的记录）",
                text4.Contains("status「bogus」不认识，没有按状态筛")
                && text4.Contains("没有符合条件的记录"),
                text4);

            // 今天的普通待办：确认重构后非隐藏路径没坏（真实 today）。
            var realToday = DayBoundary.Resolve(DateTimeOffset.Now, 0);
            var pToday = await repo.AddToDayAsync("旧账-今天的普通待办", realToday, T(10, 0));
            var text5 = await RunQueryItemsAsync(repo, new[]
            {
                new AiAction { Op = "query_items", Status = "pending", Date = Day(realToday) }
            }, realToday);
            C("C2 回归：今天（真实日界）的 status=pending 查询仍走界面清单，能查到今天的普通待办",
                text5.Contains($"id={pToday.Id}") && text5.Contains("旧账-今天的普通待办"),
                text5);

            // =====================================================================================
            // D. 源码断言：旧入口 / 托盘文案 / 旧词注释 / 关键接线
            // =====================================================================================
            var srcRoot = FindSrcRoot();
            string Src(string rel) => srcRoot is null ? string.Empty : ReadSource(srcRoot, rel);
            string Raw(string rel) => srcRoot is null ? string.Empty : ReadRaw(srcRoot, rel);

            // ---- D1 FocusSessionService.StartAsync：12-23 接回计时 = 走 EnsureCounting 开表 ----
            // 补：CanFocus 旧判据放行「Skipped 且非今天跳过」的 10′，而 EnsureCounting 对 Skipped 一律不复活；
            // 用户主动点 10′ 视为「我现在就要做」→ 回读确认确实是 Skipped 才回退 ToggleStartPauseAsync 开表，
            // Done / Abandoned / 找不到仍 return null 不开轮。今天跳过的 CanFocus=false，走不到这里。
            var focusSvc = Src(Path.Combine("DayManager.App", "Modules", "Timer", "FocusSessionService.cs"));
            C("12-23 D1 FocusSessionService.StartAsync 恢复开表：主路径 _items.EnsureCountingAsync(id)（待办→进行中+开表；暂停→继续）；仅回读确认 Status==Skipped（昨天跳过今天回来的 10′）才回退 ToggleStartPauseAsync 开表，Done/Abandoned/找不到仍 return null 不开轮；不再 MarkInProgressOnlyAsync / SetStatusAsync",
                focusSvc.Contains("var updated = await _items.EnsureCountingAsync(id);")
                && focusSvc.Contains("if (updated is null)")
                && focusSvc.Contains("if (current is not { Status: ItemStatus.Skipped })")
                && focusSvc.Contains("updated = await _items.ToggleStartPauseAsync(id);")
                && focusSvc.Contains("if (updated is null || updated.Status != ItemStatus.InProgress || updated.RunningSince is null)")
                && !focusSvc.Contains("MarkInProgressOnly")
                && !focusSvc.Contains("SetStatusAsync("),
                null);

            // ---- D2 FocusSession.EndAsync：没在计时就别 ToggleStartPause（否则会反向开表） ----
            var focus = Src(Path.Combine("DayManager.App", "Modules", "Timer", "FocusSession.cs"));
            var endIdx = focus.IndexOf("public async Task EndAsync()", StringComparison.Ordinal);
            var endBlock = endIdx >= 0 ? focus.Substring(endIdx, Math.Min(900, focus.Length - endIdx)) : string.Empty;
            C("D2 FocusSession.EndAsync 增加守卫：只有 Status=InProgress 且 RunningSince 非空才 ToggleStartPauseAsync（不再无条件调用导致反向开表）",
                endIdx >= 0 && endBlock.Contains("var current = await _items.GetByIdAsync(ItemId);")
                && endBlock.Contains("current is { Status: ItemStatus.InProgress, RunningSince: not null }")
                && endBlock.Contains("await _items.ToggleStartPauseAsync(ItemId);")
                && Regex.Matches(endBlock, @"ToggleStartPauseAsync\(").Count == 1,
                endBlock);

            // ---- D3 WindowsTray：两处旧文案都改掉 ----
            var tray = Raw(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsTray.cs"));
            C("D3 WindowsTray 托盘文案：「后台记录中」清零，默认提示改为「DayManager（后台运行）」，CreateIconData 的 szTip 复用 DefaultTrayTip",
                !tray.Contains("后台记录中")
                && tray.Contains("private const string DefaultTrayTip = \"DayManager（后台运行）\";")
                && tray.Contains("szTip = DefaultTrayTip,")
                && !Regex.IsMatch(tray, "szTip\\s*=\\s*\"DayManager"),
                null);

            // ---- D4 旧词「它记的你」注释清零（3 个文件 4 行）；时间页重写后旧「记忆/做成的搬去我页」注释一并清掉 ----
            var helpersRaw = Raw(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
            var mauiRaw = Raw(Path.Combine("DayManager.App", "MauiProgram.cs"));
            var timeRaw = Raw(Path.Combine("DayManager.App", "Modules", "Time", "TimePage.xaml"));
            C("D4 旧词清零：AgentService.Helpers / MauiProgram / TimePage 不再含「它记的你」，recall_memory 注释改为搜「记忆」；时间页重写后旧「记忆/做成的搬到『我』页」注释已清、改为新时间账（应用排行）",
                helpersRaw.Length > 0 && mauiRaw.Length > 0 && timeRaw.Length > 0
                && !helpersRaw.Contains("它记的你") && !mauiRaw.Contains("它记的你") && !timeRaw.Contains("它记的你")
                && helpersRaw.Contains("recall_memory：搜「记忆」")
                && mauiRaw.Contains("「记忆」卡片读它")
                && !timeRaw.Contains("「记忆」「做成的」都搬到「我」页了")
                && !timeRaw.Contains("「记忆」与「做成的」已搬到「我」页")
                && timeRaw.Contains("应用排行"),
                $"helpers={helpersRaw.Contains("它记的你")}; maui={mauiRaw.Contains("它记的你")}; time={timeRaw.Contains("它记的你")}");

            // ---- D5 关键接线：提醒键清理在四个仓储写入口；AgentService 隐藏状态走新查询 ----
            var editSrc = Src(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Edit.cs"));
            var brSrc = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs"));
            C("D5 改期清键接线：ItemRepository.Edit 的 RescheduleAsync / SetDeadlineAsync / SetDeadlineWithTimeAsync / SaveScheduleAsync 都调 ClearBeforeReminderStateAsync（4 处调用），键格式与 BeforeReminderService 一致",
                Regex.Matches(editSrc, @"await ClearBeforeReminderStateAsync\(db, id, ct\);").Count == 4
                && editSrc.Contains("PolicyKeys.ProactiveBeforePrefix + suffix")
                && editSrc.Contains("PolicyKeys.ProactiveBeforePrefix + \"delay.\" + suffix")
                && editSrc.Contains("oldStart != newStart || oldDue != newDue")
                && brSrc.Contains("PolicyKeys.ProactiveBeforePrefix + itemId.ToString(\"N\")")
                && brSrc.Contains("PolicyKeys.ProactiveBeforePrefix + DelayKeyPrefix + itemId.ToString(\"N\")")
                && brSrc.Contains("private const string DelayKeyPrefix = \"delay.\";"),
                $"calls={Regex.Matches(editSrc, @"await ClearBeforeReminderStateAsync\(db, id, ct\);").Count}");

            var helpersSrc = Src(Path.Combine("DayManager.Api", "Modules", "Chat", "AgentService.Helpers.cs"));
            var miscSrc = Src(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Misc.cs"));
            C("D5 query_items 隐藏状态接线：AgentService.Helpers 识别 Skipped/Abandoned 后调 GetItemsByStatusIncludingHiddenAsync（单日/范围/关键词）；仓储方法在 ItemRepository.Misc",
                helpersSrc.Contains("var hiddenStatusQuery = wanted is ItemStatus.Skipped or ItemStatus.Abandoned;")
                && helpersSrc.Contains("items = await _items.GetItemsByStatusIncludingHiddenAsync(")
                && helpersSrc.Contains("keywordOnly ? null : startDay.Value")
                && helpersSrc.Contains("keywordOnly ? null : (endDay ?? startDay.Value)")
                && miscSrc.Contains("public async Task<List<Item>> GetItemsByStatusIncludingHiddenAsync("),
                null);

            var snapSrc = Src(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemSnapshot.cs"));
            var logSrc = Src(Path.Combine("DayManager.Data", "Common", "ActionLogRepository.cs"));
            C("D5 快照/撤销接线：ItemSnapshot 三字段 From+ApplyTo 各写一遍；ActionLogRepository 用 MatchesRecordedAfter 做属性比较并对旧日志跳过重复字段",
                Regex.Matches(snapSrc, @"\bRRule = ").Count == 2
                && Regex.Matches(snapSrc, @"\bRecurrenceParentId = ").Count == 2
                && Regex.Matches(snapSrc, @"\bExDates = ").Count == 2
                && snapSrc.Contains("public string? RRule { get; init; }")
                && snapSrc.Contains("public Guid? RecurrenceParentId { get; init; }")
                && snapSrc.Contains("public string? ExDates { get; init; }")
                && logSrc.Contains("if (!MatchesRecordedAfter(item, log.AfterJson))")
                && logSrc.Contains("if (HasRepeatFields(log.BeforeJson))")
                && logSrc.Contains("private static readonly string[] RepeatSnapshotFields ="),
                $"snap={(Regex.Matches(snapSrc, @"\bRRule = ").Count, Regex.Matches(snapSrc, @"\bRecurrenceParentId = ").Count, Regex.Matches(snapSrc, @"\bExDates = ").Count)}");
        }
        finally
        {
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                try
                {
                    if (File.Exists(f))
                    {
                        File.Delete(f);
                    }
                }
                catch
                {
                    // 临时库清理失败不影响断言结果。
                }
            }
        }
    }
}
