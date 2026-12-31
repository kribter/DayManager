// 2026-12-22 第一单 · ItemUndo 包的行为测试（真 ItemTools / 真仓储 / 临时 SQLite + App 侧源码断言）。
//
// 覆盖：
//   P1-E + Q3  update_item 对 DeadlineOnly：只给 time / 只给 date / date+time 都「保截止」；旧 Timed / DayTask 行为不回归。
//   P1-C1 + Q1（12-23 接回计时后改口径）set_status in_progress / 界面「开始计时」/ /api/items/{id}/status
//               都「开始计时」：待办 → 进行中 + 开表、暂停中 → 继续、已了结不复活、已在计时不重复开段；
//               旧的「只改状态、不开表」口径按设计稿回退（旧 MarkInProgressOnlyAsync 仅作旧口径保留，不再是入口）。
//   P2-3       撤销冲突不再假成功（UndoneCount=0、Success=false）；UI 以 result.Ok（= 仓库 Success 口径）判成功。
//   P2-5c      同批日志 CreatedAt 按 entries 顺序逐条 +1 毫秒（库按 Unix 毫秒存，tick 级会被截掉），
//              撤销天然逆序（先 update 后 create）。
//   P2-5b      ItemTools.ExecuteAsync 没有实际写入时 BatchId=null（不原样回传 sharedBatch 幽灵批）。
//
// 只引用 Api + Data + Core（不引用 App 类型）；App 侧行为用源码断言。临时库在 Path.GetTempPath()，不碰真库。

using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Data.Common;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261222ItemUndo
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

    // 找仓库根的 src 目录（从 bin 目录 / 当前目录一层层往上找，和 Program.cs 的 FindSrcRoot 同口径）。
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

    // 读源码并去掉注释：负向断言（「不再包含 …」）不能被注释里的旧代码/说明文字误导。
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

    private static string Json(Item item) => System.Text.Json.JsonSerializer.Serialize(ItemSnapshot.From(item));

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dm-fix-itemundo-{Guid.NewGuid():N}.db");
        var factory = new TempFactory(dbPath);

        try
        {
            await using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
            }

            var repo = new ItemRepository(factory);
            var logs = new ActionLogRepository(factory);
            var policy = new PolicyRepository(factory);
            var tools = new ItemTools(factory, repo, logs, policy);

            async Task<Item?> Reload(Guid id) => await repo.GetByIdAsync(id);

            async Task<int> SegCount(Guid id)
            {
                await using var db = factory.CreateDbContext();
                return await db.WorkSegments.CountAsync(x => x.ItemId == id);
            }

            async Task<int> OpenSegCount(Guid id)
            {
                await using var db = factory.CreateDbContext();
                return await db.WorkSegments.CountAsync(x => x.ItemId == id && x.EndAt == null);
            }

            async Task<List<ActionLog>> LogsOf(Guid batchId)
            {
                await using var db = factory.CreateDbContext();
                return await db.ActionLogs.AsNoTracking().Where(x => x.BatchId == batchId)
                    .OrderBy(x => x.CreatedAt).ToListAsync();
            }

            async Task<Item?> ReloadIncludingDeleted(Guid id)
            {
                await using var db = factory.CreateDbContext();
                return await db.Items.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            }

            async Task<(ActionOutcome O, Item? I)> RunTool(AiAction a)
            {
                var (outs, _) = await tools.ExecuteAsync(new[] { a }, "fix-itemundo");
                var o = outs[0];
                return (o, o.Id is { } oid ? await repo.GetByIdAsync(oid) : null);
            }

            // 固定用三天后的自然日做基准（不依赖当前时刻；DayBoundary hour=0 = 自然日）。
            var day0 = DayBoundary.Resolve(DateTimeOffset.Now, 0).AddDays(3);
            string Day(DateOnly d) => d.ToString("yyyy-MM-dd");
            var t0 = DateTimeOffset.Now;

            // =====================================================================================
            // A. P1-E + Q3：update_item 对 DeadlineOnly 的日程字段统一「保截止」
            // =====================================================================================
            var (peBaseO, peBaseI) = await RunTool(new AiAction
            {
                Op = "create_item", Title = "P1-E-交报告", DueDate = Day(day0), Time = "18:00"
            });
            check("P1-E/Q3 基线：create dueDate+time → DeadlineOnly 18:00、StartAt/EndAt=null",
                peBaseO.Ok && peBaseI is not null && peBaseI.Shape == ItemShape.DeadlineOnly
                && peBaseI.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(18, 0))
                && peBaseI.StartAt is null && peBaseI.EndAt is null, peBaseO.Detail);

            // P1-E：「交报告」DueAt 某日 18:00 → 只给 {id, time:"17:00"} → 仍 DeadlineOnly、同日 17:00、StartAt=null。
            var (pe1O, pe1I) = await RunTool(new AiAction { Op = "update_item", Id = peBaseI!.Id, Time = "17:00" });
            check("P1-E update_item 只给 time：原 18:00 截止 → 仍 DeadlineOnly、同日 17:00、StartAt/EndAt=null（不再变 Timed 丢截止）",
                pe1O.Ok && pe1I is not null && pe1I.Shape == ItemShape.DeadlineOnly
                && pe1I.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(17, 0))
                && pe1I.StartAt is null && pe1I.EndAt is null
                && pe1O.Detail.Contains("改了 时间"), pe1O.Detail);

            // Q3：只给 date → 仍 DeadlineOnly、新日期、原 18:00 保留；changed 记「截止」而不是「日期」。
            var (q3aO, q3aI) = await RunTool(new AiAction
            {
                Op = "create_item", Title = "Q3-改截止", DueDate = Day(day0), Time = "18:00"
            });
            var (q3bO, q3bI) = await RunTool(new AiAction { Op = "update_item", Id = q3aI!.Id, Date = Day(day0.AddDays(1)) });
            check("Q3 update_item 只给 date：仍 DeadlineOnly、DueAt=新日期 18:00（原时刻保留）、StartAt/EndAt=null；详情记「截止」不是「日期」",
                q3bO.Ok && q3bI is not null && q3bI.Shape == ItemShape.DeadlineOnly
                && q3bI.DueAt?.ToLocalTime() == day0.AddDays(1).ToDateTime(new TimeOnly(18, 0))
                && q3bI.StartAt is null && q3bI.EndAt is null
                && q3bO.Detail.EndsWith("（改了 截止）") && !q3bO.Detail.Contains("改了 日期"), q3bO.Detail);

            // date + time 都给：DeadlineOnly、那天那个时刻。
            var (q3cO, q3cI) = await RunTool(new AiAction
            {
                Op = "update_item", Id = q3aI!.Id, Date = Day(day0.AddDays(2)), Time = "09:30"
            });
            check("Q3 update_item 给 date+time：仍 DeadlineOnly、DueAt=day0+2 09:30、StartAt/EndAt=null；详情含「截止」「时间」不含「日期」",
                q3cO.Ok && q3cI is not null && q3cI.Shape == ItemShape.DeadlineOnly
                && q3cI.DueAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(9, 30))
                && q3cI.StartAt is null && q3cI.EndAt is null
                && q3cO.Detail.EndsWith("（改了 截止、时间）") && !q3cO.Detail.Contains("改了 日期"), q3cO.Detail);

            // 原 23:59 哨兵：只给 time → 17:00（同一天）；只给 date → 新日期仍 23:59:59.999。
            var (q3dO, q3dI) = await RunTool(new AiAction { Op = "create_item", Title = "Q3-无时刻截止-只给time", DueDate = Day(day0) });
            check("Q3 基线：dueDate 只给日期 → DeadlineOnly、DueAt=当天 23:59:59.999（无具体时刻哨兵）",
                q3dO.Ok && q3dI is not null && q3dI.Shape == ItemShape.DeadlineOnly
                && q3dI.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(23, 59, 59, 999)), q3dO.Detail);
            var (q3eO, q3eI) = await RunTool(new AiAction { Op = "update_item", Id = q3dI!.Id, Time = "17:00" });
            check("P1-E 原 23:59 哨兵只给 time → 仍 DeadlineOnly、同日 17:00（升成有具体时刻的截止）",
                q3eO.Ok && q3eI is not null && q3eI.Shape == ItemShape.DeadlineOnly
                && q3eI.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(17, 0))
                && q3eI.StartAt is null, q3eO.Detail);

            var (q3fO, q3fI) = await RunTool(new AiAction { Op = "create_item", Title = "Q3-无时刻截止-只给date", DueDate = Day(day0) });
            var (q3gO, q3gI) = await RunTool(new AiAction { Op = "update_item", Id = q3fI!.Id, Date = Day(day0.AddDays(2)) });
            check("Q3 原 23:59 哨兵只给 date → 仍 DeadlineOnly、新日期 23:59:59.999（不变成 DayTask、不冒假时刻）",
                q3gO.Ok && q3gI is not null && q3gI.Shape == ItemShape.DeadlineOnly
                && q3gI.DueAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(23, 59, 59, 999))
                && q3gI.StartAt is null && q3gI.EndAt is null, q3gO.Detail);

            // dueDate（±time）仍截止：Timed 改成截止、DeadlineOnly 用 dueDate 只改日期保原时刻。
            var (q3hO, q3hI) = await RunTool(new AiAction
            {
                Op = "create_item", Title = "Q3-Timed改截止", Date = Day(day0), Time = "15:00"
            });
            var (q3iO, q3iI) = await RunTool(new AiAction
            {
                Op = "update_item", Id = q3hI!.Id, DueDate = Day(day0.AddDays(4)), Time = "09:30"
            });
            check("旧行为：Timed(15:00) 用 dueDate+time 改成截止 → DeadlineOnly day0+4 09:30、StartAt/EndAt 清掉",
                q3iO.Ok && q3iI is not null && q3iI.Shape == ItemShape.DeadlineOnly
                && q3iI.DueAt?.ToLocalTime() == day0.AddDays(4).ToDateTime(new TimeOnly(9, 30))
                && q3iI.StartAt is null && q3iI.EndAt is null, q3iO.Detail);
            var (q3jO, q3jI) = await RunTool(new AiAction { Op = "update_item", Id = q3iI!.Id, DueDate = Day(day0.AddDays(5)) });
            check("旧行为：DeadlineOnly 只给 dueDate 改日期 → 原 09:30 截止时刻保留",
                q3jO.Ok && q3jI is not null && q3jI.Shape == ItemShape.DeadlineOnly
                && q3jI.DueAt?.ToLocalTime() == day0.AddDays(5).ToDateTime(new TimeOnly(9, 30)), q3jO.Detail);

            // DeadlineOnly 上的 repeat / noVerdict 拦截保留（含这次新归入截止分支的 date / time 组合）。
            var (q3dlO, q3dlI) = await RunTool(new AiAction { Op = "create_item", Title = "Q3-拦截", DueDate = Day(day0), Time = "18:00" });
            var (q3r1O, _) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI!.Id, Repeat = "daily" });
            var (q3r2O, _) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI!.Id, NoVerdict = true });
            var (q3r3O, _) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI!.Id, Date = Day(day0.AddDays(1)), Repeat = "daily" });
            var (q3r4O, _) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI!.Id, Date = Day(day0.AddDays(1)), NoVerdict = true });
            var (q3r5O, _) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI!.Id, Time = "17:00", Repeat = "workdays" });
            var q3dlAfter = (await Reload(q3dlI.Id))!;
            check("Q3 DeadlineOnly 的 repeat / noVerdict 拦截保留：单独 repeat=daily / noVerdict=true、date+repeat、date+noVerdict、time+repeat 全 Fail 且记录不变",
                !q3r1O.Ok && !q3r2O.Ok && !q3r3O.Ok && !q3r4O.Ok && !q3r5O.Ok
                && q3dlAfter.Shape == ItemShape.DeadlineOnly
                && q3dlAfter.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(18, 0))
                && q3dlAfter.RRule is null && q3dlAfter.VerdictMode != VerdictMode.Never,
                $"{q3r1O.Detail} | {q3r2O.Detail} | {q3r3O.Detail} | {q3r4O.Detail} | {q3r5O.Detail}");
            var (q3r6O, q3r6I) = await RunTool(new AiAction { Op = "update_item", Id = q3dlI.Id, Repeat = "none" });
            check("旧行为：DeadlineOnly 只给 repeat=none → 允许且仍 DeadlineOnly 18:00（不丢截止）",
                q3r6O.Ok && q3r6I is not null && q3r6I.Shape == ItemShape.DeadlineOnly
                && q3r6I.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(18, 0)), q3r6O.Detail);

            // ---- 旧行为回归：Timed / DayTask / 无时间 ----
            var (rg1O, rg1I) = await RunTool(new AiAction { Op = "create_item", Title = "回归-Timed15", Date = Day(day0), Time = "15:00" });
            check("旧行为基线：create date+time → Timed 15:00、DueAt=null",
                rg1O.Ok && rg1I is not null && rg1I.Shape == ItemShape.Timed
                && rg1I.StartAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(15, 0))
                && rg1I.DueAt is null, rg1O.Detail);
            var (rg2O, rg2I) = await RunTool(new AiAction { Op = "update_item", Id = rg1I!.Id, Date = Day(day0.AddDays(2)) });
            check("旧行为：Timed 只给 date → 保留 15:00、仍 Timed、新日期、DueAt=null",
                rg2O.Ok && rg2I is not null && rg2I.Shape == ItemShape.Timed
                && rg2I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(15, 0))
                && rg2I.DueAt is null, rg2O.Detail);
            var (rg3O, rg3I) = await RunTool(new AiAction { Op = "update_item", Id = rg1I!.Id, Time = "16:00" });
            check("旧行为：Timed 只给 time → 同日换开始时刻 16:00、仍 Timed",
                rg3O.Ok && rg3I is not null && rg3I.Shape == ItemShape.Timed
                && rg3I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(16, 0)), rg3O.Detail);

            var (rg4O, rg4I) = await RunTool(new AiAction { Op = "create_item", Title = "回归-DayTask", Date = Day(day0) });
            check("旧行为基线：create date-only → DayTask、无 StartAt、DueAt=当天 23:59:59.999",
                rg4O.Ok && rg4I is not null && rg4I.Shape == ItemShape.DayTask && rg4I.StartAt is null
                && rg4I.DueAt?.ToLocalTime() == day0.ToDateTime(new TimeOnly(23, 59, 59, 999)), rg4O.Detail);
            var (rg5O, rg5I) = await RunTool(new AiAction { Op = "update_item", Id = rg4I!.Id, Date = Day(day0.AddDays(1)) });
            check("旧行为：DayTask 只给 date → 仍 DayTask、无 StartAt、Day=day0+1",
                rg5O.Ok && rg5I is not null && rg5I.Shape == ItemShape.DayTask && rg5I.StartAt is null
                && rg5I.DueAt?.ToLocalTime() == day0.AddDays(1).ToDateTime(new TimeOnly(23, 59, 59, 999)), rg5O.Detail);
            var (rg6O, rg6I) = await RunTool(new AiAction { Op = "update_item", Id = rg4I!.Id, Date = Day(day0.AddDays(2)), Time = "08:15" });
            check("旧行为：DayTask 给 date+time → Timed、day0+2 08:15、DueAt=null",
                rg6O.Ok && rg6I is not null && rg6I.Shape == ItemShape.Timed
                && rg6I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(8, 15))
                && rg6I.DueAt is null, rg6O.Detail);

            // Timed 10:00–11:00：只给 date 保留起止；只给 time 清结束时刻。
            var (rg7O, rg7I) = await RunTool(new AiAction { Op = "create_item", Title = "回归-10到11", Date = Day(day0), Time = "10:00" });
            await using (var dbEnd = factory.CreateDbContext())
            {
                var e = await dbEnd.Items.FirstAsync(x => x.Id == rg7I!.Id);
                e.EndAt = new DateTimeOffset(day0.ToDateTime(new TimeOnly(11, 0)));
                await dbEnd.SaveChangesAsync();
            }

            var (rg8O, rg8I) = await RunTool(new AiAction { Op = "update_item", Id = rg7I!.Id, Date = Day(day0.AddDays(2)) });
            check("旧行为：Timed(10:00–11:00) 只给 date → 保留 10:00–11:00、落新日期",
                rg8O.Ok && rg8I is not null && rg8I.Shape == ItemShape.Timed
                && rg8I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(10, 0))
                && rg8I.EndAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(11, 0)), rg8O.Detail);
            var (rg9O, rg9I) = await RunTool(new AiAction { Op = "update_item", Id = rg7I!.Id, Time = "14:00" });
            check("旧行为：Timed(10:00–11:00) 只给 time → 同日 14:00 开始、结束时刻清掉（EndAt=null）",
                rg9O.Ok && rg9I is not null && rg9I.Shape == ItemShape.Timed
                && rg9I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(14, 0))
                && rg9I.EndAt is null, rg9O.Detail);

            // 只改标题/备注不碰日程（scheduleTouched=false）。
            var (rg10O, rg10I) = await RunTool(new AiAction { Op = "update_item", Id = rg7I!.Id, Title = "回归-只改标题" });
            check("旧行为：Timed 只给 title → 日程原样不动（仍 day0+2 14:00、Timed、EndAt=null）",
                rg10O.Ok && rg10I is not null && rg10I.Title == "回归-只改标题" && rg10I.Shape == ItemShape.Timed
                && rg10I.StartAt?.ToLocalTime() == day0.AddDays(2).ToDateTime(new TimeOnly(14, 0))
                && rg10I.EndAt is null, rg10O.Detail);

            // =====================================================================================
            // B. P1-C1 + Q1（12-23 接回）：in_progress = 开始计时（真 ItemTools + 真仓储 + 临时库）
            //    待办 → 进行中 + 开表；暂停中 → 继续；已了结不复活；已在计时不重复开段。
            // =====================================================================================
            var c1 = await repo.AddAsync("P1-C1-Pending", t0.AddMinutes(30));
            var (c1O, _) = await RunTool(new AiAction { Op = "set_status", Id = c1.Id, Status = "in_progress" });
            var c1R = (await Reload(c1.Id))!;
            check("12-23 ItemTools set_status in_progress：Pending → InProgress + 开表（Ok 文案「改成 进行中」；StartedAt/RunningSince 写入、1 个开段；CompletedAt/ActualMinutes/AutoStoppedAt 仍 null）",
                c1O.Ok && c1O.Detail == "改成 进行中" && c1O.Id == c1.Id
                && c1R.Status == ItemStatus.InProgress
                && c1R.StartedAt is not null && c1R.RunningSince is not null && c1R.CompletedAt is null
                && c1R.ActualMinutes is null && c1R.AutoStoppedAt is null
                && await SegCount(c1.Id) == 1 && await OpenSegCount(c1.Id) == 1,
                $"{c1O.Detail}; status={c1R.Status}; started={c1R.StartedAt}; running={c1R.RunningSince}; actual={c1R.ActualMinutes}; segs={await SegCount(c1.Id)}");

            var c1Running = c1R.RunningSince;
            var c1Started = c1R.StartedAt;
            await Task.Delay(30);
            var (c1bO, _) = await RunTool(new AiAction { Op = "set_status", Id = c1.Id, Status = "in_progress" });
            var c1bR = (await Reload(c1.Id))!;
            check("12-23 ItemTools set_status in_progress 幂等：已在计时再调 → Ok、RunningSince/StartedAt 原样、仍 1 段（不重复开段）",
                c1bO.Ok && c1bO.Detail == "改成 进行中"
                && c1bR.Status == ItemStatus.InProgress
                && c1bR.RunningSince == c1Running && c1bR.StartedAt == c1Started
                && c1bR.ActualMinutes is null
                && await SegCount(c1.Id) == 1 && await OpenSegCount(c1.Id) == 1,
                $"running={c1bR.RunningSince}; segs={await SegCount(c1.Id)}");

            // 暂停中（InProgress + RunningSince 空）→ 继续：重设 RunningSince、开新段、StartedAt 不覆盖。
            var paused1 = await repo.AddAsync("P1-C1-暂停中", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(paused1.Id);
            var pausedStarted = (await Reload(paused1.Id))!.StartedAt;
            await Task.Delay(30);
            await repo.ToggleStartPauseAsync(paused1.Id);   // 暂停，表停
            var pausedBefore = (await Reload(paused1.Id))!;
            var (pausedO, _) = await RunTool(new AiAction { Op = "set_status", Id = paused1.Id, Status = "in_progress" });
            var pausedAfter = (await Reload(paused1.Id))!;
            check("12-23 ItemTools set_status in_progress 对暂停中：继续计时——Ok、RunningSince 重设非空、StartedAt 不覆盖、开新段（共 2 段，1 个开段）",
                pausedBefore.Status == ItemStatus.InProgress && pausedBefore.RunningSince is null
                && pausedO.Ok && pausedO.Detail == "改成 进行中"
                && pausedAfter.Status == ItemStatus.InProgress && pausedAfter.RunningSince is not null
                && pausedAfter.StartedAt == pausedStarted
                && await SegCount(paused1.Id) == 2 && await OpenSegCount(paused1.Id) == 1,
                $"running={pausedAfter.RunningSince}; started={pausedAfter.StartedAt}; segs={await SegCount(paused1.Id)}");

            foreach (var (status, title) in new[]
                     {
                         (ItemStatus.Done, "P1-C1-Done"),
                         (ItemStatus.Skipped, "P1-C1-Skipped"),
                         (ItemStatus.Abandoned, "P1-C1-Abandoned")
                     })
            {
                var it = await repo.AddAsync(title, t0.AddMinutes(30));
                await repo.SetStatusAsync(it.Id, status);
                var before = (await Reload(it.Id))!;
                var (o, _) = await RunTool(new AiAction { Op = "set_status", Id = it.Id, Status = "in_progress" });
                var after = (await Reload(it.Id))!;
                check($"12-23 ItemTools set_status in_progress 对 {status}：Fail（用户可读、不泄漏内部名/guid）、不复活、状态与时间戳不变、无计时段",
                    !o.Ok && o.Id is null
                    && o.Detail.Contains("不能改回进行中")
                    && !o.Detail.Contains("MarkInProgressOnly") && !o.Detail.Contains("EnsureCounting") && !o.Detail.Contains("SetStatusAsync")
                    && !o.Detail.Contains("_items") && !o.Detail.Contains(it.Id.ToString())
                    && after.Status == status && after.Title == before.Title
                    && after.CompletedAt == before.CompletedAt && after.SkippedAt == before.SkippedAt
                    && after.AbandonedAt == before.AbandonedAt && after.StartedAt == before.StartedAt
                    && after.RunningSince is null && await SegCount(it.Id) == 0,
                    $"{o.Detail}; status={after.Status}; segs={await SegCount(it.Id)}");
            }

            // 其他状态照旧走 SetStatusAsync：done / skipped / pending / abandoned。
            var other = await repo.AddAsync("P1-C1-其他状态", t0.AddMinutes(30));
            var (doneO, _) = await RunTool(new AiAction { Op = "set_status", Id = other.Id, Status = "done" });
            var doneR = (await Reload(other.Id))!;
            check("12-23 旧行为：set_status done 仍走 SetStatusAsync → Ok「改成 已完成」、CompletedAt/StartedAt 写入、0 段",
                doneO.Ok && doneO.Detail == "改成 已完成" && doneR.Status == ItemStatus.Done
                && doneR.CompletedAt is not null && doneR.StartedAt is not null && await SegCount(other.Id) == 0, doneO.Detail);
            var (pendO, _) = await RunTool(new AiAction { Op = "set_status", Id = other.Id, Status = "pending" });
            var pendR = (await Reload(other.Id))!;
            check("12-23 旧行为：set_status pending → Ok「改成 未开始」、CompletedAt 清掉",
                pendO.Ok && pendO.Detail == "改成 未开始" && pendR.Status == ItemStatus.Pending
                && pendR.CompletedAt is null, pendO.Detail);
            var (skipO, _) = await RunTool(new AiAction { Op = "set_status", Id = other.Id, Status = "skipped", Reason = "今天有事" });
            var skipR = (await Reload(other.Id))!;
            check("12-23 旧行为：set_status skipped + reason → Ok「改成 今天跳过」、SkipReason=今天有事、SkippedAt 写入",
                skipO.Ok && skipO.Detail == "改成 今天跳过" && skipR.Status == ItemStatus.Skipped
                && skipR.SkipReason == "今天有事" && skipR.SkippedAt is not null, skipO.Detail);
            var (abanO, _) = await RunTool(new AiAction { Op = "set_status", Id = other.Id, Status = "abandoned" });
            var abanR = (await Reload(other.Id))!;
            check("12-23 旧行为：set_status abandoned → Ok「改成 放弃」、AbandonedAt 写入",
                abanO.Ok && abanO.Detail == "改成 放弃" && abanR.Status == ItemStatus.Abandoned
                && abanR.AbandonedAt is not null, abanO.Detail);

            // in_progress 找不到 / 未知状态。
            var missingId = Guid.NewGuid();
            var (missO, _) = await RunTool(new AiAction { Op = "set_status", Id = missingId, Status = "in_progress" });
            check("12-23 set_status in_progress 不存在的 id → Fail、用户可读（不泄漏 guid / 内部方法名）、不产生计时段",
                !missO.Ok && missO.Detail.Contains("不能改回进行中")
                && !missO.Detail.Contains(missingId.ToString()) && !missO.Detail.Contains("MarkInProgressOnly")
                && !missO.Detail.Contains("EnsureCounting"),
                missO.Detail);
            var (badO, _) = await RunTool(new AiAction { Op = "set_status", Id = other.Id, Status = "bogus" });
            check("12-23 set_status 未知状态仍 Fail 并列出可用状态", !badO.Ok && badO.Detail.Contains("不认识"), badO.Detail);

            // ---- 源码断言：UI / API 接线 ----
            var srcRoot = FindSrcRoot();
            string Src(string rel) => srcRoot is null ? string.Empty : ReadSource(srcRoot, rel);

            var handlers = Src(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Handlers.cs"));
            var inProgIdx = handlers.IndexOf("if (status.Value == ItemStatus.InProgress)", StringComparison.Ordinal);
            var countCallIdx = handlers.IndexOf("_items.EnsureCountingAsync(action.Id.Value, ct)", StringComparison.Ordinal);
            var setCallIdx = handlers.IndexOf("await _items.SetStatusAsync(action.Id.Value, status.Value, action.Reason, ct)", StringComparison.Ordinal);
            check("12-23 接线 ItemTools.Handlers：in_progress 先分流到 _items.EnsureCountingAsync（开表），其余状态仍走 _items.SetStatusAsync；不再调 MarkInProgressOnlyAsync / SetStatusAsync(InProgress)",
                inProgIdx >= 0 && countCallIdx > inProgIdx && setCallIdx > countCallIdx
                && handlers.Contains("不能改回进行中")
                && !handlers.Contains("MarkInProgressOnlyAsync")
                && !handlers.Contains("SetStatusAsync(action.Id.Value, ItemStatus.InProgress"),
                $"idx={inProgIdx}/{countCallIdx}/{setCallIdx}");

            var actions = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemActionService.cs"));
            check("12-23 接线 ItemActionService：菜单「开始计时」→ changed = await StartCountingAsync(item) → _items.EnsureCountingAsync(item.Id)；不再走 MarkInProgressOnlyAsync / SetStatusAsync(item, ItemStatus.InProgress)",
                Regex.IsMatch(actions, "case MenuStartCounting:\\s*changed = await StartCountingAsync\\(item\\);")
                && actions.Contains("private const string MenuStartCounting = \"开始计时\";")
                && actions.Contains("var updated = await _items.EnsureCountingAsync(item.Id);")
                && !actions.Contains("MarkInProgressOnlyAsync")
                && !actions.Contains("标记为进行中")
                && !actions.Contains("SetStatusAsync(item, ItemStatus.InProgress)")
                && !actions.Contains("await SetStatusAsync(item, ItemStatus.InProgress)")
                && Regex.IsMatch(actions, "if \\(updated is null\\)\\s*\\{\\s*return false;\\s*\\}\\s*item\\.Update\\(updated\\);\\s*return true;"), null);
            check("12-23 接线 ItemActionService：「标记完成 / 改回待办 / 撤销跳过」等其他状态仍走 SetStatusAsync；开始计时返回 null 不算改过（不触发 onChanged）；「开始计时」只给 Pending 的非容器条目，跳过项的第三入口仍关着",
                actions.Contains("await SetStatusAsync(item, ItemStatus.Done);")
                && actions.Contains("await SetStatusAsync(item, ItemStatus.Pending);")
                && actions.Contains("changed = await StartCountingAsync(item);")
                && actions.Contains("if (changed && onChanged is not null)")
                && actions.Contains("!isContainer && item.Item.Status == ItemStatus.Pending"), null);

            var storeIface = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "IItemStore.cs"));
            var storeImpl = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "LocalItemStore.cs"));
            var statusRepo = Src(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Status.cs"));
            check("12-23 接线 IItemStore / LocalItemStore：新增 EnsureCountingAsync 接口并转发 items.EnsureCountingAsync；旧 MarkInProgressOnlyAsync 保留在仓储/窄接口（只作 12-22 旧口径，不再是计时入口）",
                storeIface.Contains("Task<Item?> EnsureCountingAsync(Guid id, CancellationToken ct = default);")
                && Regex.IsMatch(storeImpl,
                    "public Task<Item\\?> EnsureCountingAsync\\(Guid id, CancellationToken ct = default\\) =>\\s*items\\.EnsureCountingAsync\\(id, ct\\);")
                && statusRepo.Contains("public async Task<Item?> MarkInProgressOnlyAsync(Guid id, CancellationToken ct = default)")
                && storeIface.Contains("MarkInProgressOnlyAsync"),
                null);

            var ep = Src(Path.Combine("DayManager.Api", "Program.Endpoints.Items.cs"));
            var epBranch = ep.IndexOf("if (parsed.Value == ItemStatus.InProgress)", StringComparison.Ordinal);
            var epGet = ep.IndexOf("var existing = await items.GetByIdAsync(id, ct);", StringComparison.Ordinal);
            var epConflict = ep.IndexOf("existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress)", StringComparison.Ordinal);
            var epCount = ep.IndexOf("var counted = await items.EnsureCountingAsync(id, ct);", StringComparison.Ordinal);
            var epLatest = ep.IndexOf("var latest = await items.GetByIdAsync(id, ct);", StringComparison.Ordinal);
            var epSet = ep.IndexOf("var updated = await items.SetStatusAsync(id, parsed.Value, request.Reason, ct);", StringComparison.Ordinal);
            check("12-23 接线 /api/items/{id}/status：InProgress 分支先查 GetByIdAsync（查无 404 → 非 Pending/InProgress 409）→ EnsureCountingAsync（待办开表 / 暂停继续 / 已在计时幂等 200；返回 null 再查最新状态给 404/409）；不再调 MarkInProgressOnlyAsync；其他状态仍走 SetStatusAsync",
                epBranch >= 0 && epGet > epBranch && epConflict > epGet && epCount > epConflict
                && epLatest > epCount && epSet > epLatest
                && ep.Contains("Results.Conflict(new { error = \"这条已经完成 / 跳过 / 放弃了，不能改回进行中\" })")
                && ep.Contains("Results.NotFound(new { error = \"找不到这条记录\" })")
                && ep.Contains("if (counted is not null)") && ep.Contains("return Results.Ok(counted);")
                && !ep.Contains("MarkInProgressOnlyAsync")
                && !ep.Contains("return Results.Ok(existing);"),
                $"idx={epBranch}/{epGet}/{epConflict}/{epCount}/{epLatest}/{epSet}");

            // =====================================================================================
            // C. P2-3：撤销冲突不再假成功
            // =====================================================================================
            var u1 = await repo.AddAsync("P2-3-正常", t0.AddMinutes(30));
            var u1Before = ItemSnapshot.From(u1);
            var u1After = (await repo.SetStatusAsync(u1.Id, ItemStatus.Done))!;
            var normalBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.StatusChange, u1.Id,
                    System.Text.Json.JsonSerializer.Serialize(u1Before),
                    System.Text.Json.JsonSerializer.Serialize(ItemSnapshot.From(u1After)))
            }, "P2-3-正常批");
            var normalUndo = await logs.UndoBatchAsync(normalBatch);
            var normalRow = (await Reload(u1.Id))!;
            var normalRows = await LogsOf(normalBatch);
            check("P2-3 正常批（无冲突）不回归：Success=true、UndoneCount=1、状态回 Pending、UndoneAt 落库、批次不再可撤",
                normalUndo.Success && normalUndo.UndoneCount == 1 && !normalUndo.HasConflicts
                && normalRow.Status == ItemStatus.Pending
                && normalRows.Count == 1 && normalRows[0].UndoneAt is not null
                && !(await logs.GetUndoableBatchesAsync(50)).Any(x => x.BatchId == normalBatch),
                $"{normalUndo.Message}; success={normalUndo.Success}");

            var c1u = await repo.AddAsync("P2-3-冲突", t0.AddMinutes(30));
            var c1uBefore = ItemSnapshot.From(c1u);
            var c1uAfter = (await repo.SetStatusAsync(c1u.Id, ItemStatus.Done))!;
            var conflictBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.StatusChange, c1u.Id,
                    System.Text.Json.JsonSerializer.Serialize(c1uBefore),
                    System.Text.Json.JsonSerializer.Serialize(ItemSnapshot.From(c1uAfter)))
            }, "P2-3-冲突批");
            await repo.RenameAsync(c1u.Id, "P2-3-我自己改过");

            var conflictUndo = await logs.UndoBatchAsync(conflictBatch);
            var c1uNow = (await Reload(c1u.Id))!;
            var c1uRows = await LogsOf(conflictBatch);
            check("P2-3 冲突批：UndoneCount=0、Success=false、HasConflicts=true、Message 仍是冲突说明（区分「没撤」与「没撤成」）",
                conflictUndo.UndoneCount == 0 && !conflictUndo.Success && conflictUndo.HasConflicts
                && conflictUndo.Conflicts.Count == 1 && conflictUndo.Message.Contains("没有动它们")
                && !conflictUndo.Message.Contains("已撤销"),
                $"undone={conflictUndo.UndoneCount}, success={conflictUndo.Success}, conflicts={conflictUndo.Conflicts.Count}, msg={conflictUndo.Message}");
            check("P2-3 冲突批：DB 一条没改（后来的标题与 Done 状态保住）、日志 UndoneAt 仍 null、批次仍可撤（重启后按钮仍可点）",
                c1uNow.Title == "P2-3-我自己改过" && c1uNow.Status == ItemStatus.Done
                && c1uRows.Count == 1 && c1uRows[0].UndoneAt is null
                && (await logs.GetUndoableBatchesAsync(50)).Any(x => x.BatchId == conflictBatch),
                $"title={c1uNow.Title}, status={c1uNow.Status}, undoneAt={c1uRows.FirstOrDefault()?.UndoneAt}");

            var forcedUndo = await logs.UndoBatchAsync(conflictBatch, force: true);
            var c1uForced = (await Reload(c1u.Id))!;
            check("P2-3 强制撤销不回归：同批 force=true → Success=true、UndoneCount=1、回到操作前快照（标题/状态恢复）、UndoneAt 落库",
                forcedUndo.Success && forcedUndo.UndoneCount == 1 && !forcedUndo.HasConflicts
                && c1uForced.Title == "P2-3-冲突" && c1uForced.Status == ItemStatus.Pending
                && (await LogsOf(conflictBatch)).All(x => x.UndoneAt is not null),
                $"{forcedUndo.Message}; title={c1uForced.Title}, status={c1uForced.Status}");

            // 单条撤销（UndoOneAsync）不回归：未冲突 → 1；被后改 → 0 + 冲突。
            var o1 = await repo.AddAsync("P2-3-单条一", t0.AddMinutes(30));
            var o1Before = ItemSnapshot.From(o1);
            var o1After = (await repo.SetStatusAsync(o1.Id, ItemStatus.Done))!;
            var o2 = await repo.AddAsync("P2-3-单条二", t0.AddMinutes(30));
            var o2Before = ItemSnapshot.From(o2);
            var o2After = (await repo.SetStatusAsync(o2.Id, ItemStatus.Done))!;
            var oneBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.StatusChange, o1.Id,
                    System.Text.Json.JsonSerializer.Serialize(o1Before),
                    System.Text.Json.JsonSerializer.Serialize(ItemSnapshot.From(o1After))),
                new ActionLogRepository.ActionEntry(ActionType.StatusChange, o2.Id,
                    System.Text.Json.JsonSerializer.Serialize(o2Before),
                    System.Text.Json.JsonSerializer.Serialize(ItemSnapshot.From(o2After)))
            }, "P2-3-单条批");
            var oneRows = await LogsOf(oneBatch);
            var o1Log = oneRows.First(x => x.TargetId == o1.Id);
            var o2Log = oneRows.First(x => x.TargetId == o2.Id);
            await repo.RenameAsync(o2.Id, "P2-3-单条二后改");
            var oneOk = await logs.UndoOneAsync(o1Log.Id);
            var oneConflict = await logs.UndoOneAsync(o2Log.Id);
            var o1Now = (await Reload(o1.Id))!;
            var o2Now = (await Reload(o2.Id))!;
            check("P2-3 单条路径不回归：未冲突那条 UndoOne → Success/UndoneCount=1/回 Pending；被后改那条 → UndoneCount=0/Success=false/HasConflicts 且 DB 不变",
                oneOk.Success && oneOk.UndoneCount == 1 && !oneOk.HasConflicts
                && o1Now.Status == ItemStatus.Pending
                && oneConflict.UndoneCount == 0 && !oneConflict.Success && oneConflict.HasConflicts
                && o2Now.Title == "P2-3-单条二后改" && o2Now.Status == ItemStatus.Done,
                $"oneOk={oneOk.UndoneCount}/{oneOk.Success}; oneConflict={oneConflict.UndoneCount}/{oneConflict.Success}");

            // ---- 源码断言：UI 用 result.Ok（= 仓库 UndoResult.Success 口径）判成功 ----
            var undoCs = Src(Path.Combine("DayManager.App", "Modules", "Chat", "ChatViewModel.Undo.cs"));
            var okIdx = undoCs.IndexOf("if (result.Ok)", StringComparison.Ordinal);
            var markIdx = undoCs.IndexOf("bubble.MarkUndone();", StringComparison.Ordinal);
            var markAsyncIdx = undoCs.IndexOf("_chat.MarkUndoneAsync(", StringComparison.Ordinal);
            var elseConflictIdx = undoCs.IndexOf("else if (result.HasConflicts)", StringComparison.Ordinal);
            check("P2-3 ChatViewModel.Undo：成功判据改成 result.Ok（= UndoneCount>0 && !HasConflicts，仓库 UndoResult.Success 的 App 侧同名口径）；不再用 result.UndoneCount > 0",
                okIdx >= 0 && !undoCs.Contains("result.UndoneCount > 0")
                && undoCs.Contains("else if (result.HasConflicts)")
                && !undoCs.Contains("result.Success"),
                $"okIdx={okIdx}");
            check("P2-3 ChatViewModel.Undo：bubble.MarkUndone() 与 _chat.MarkUndoneAsync 只在成功分支内（Ok 之后、else if HasConflicts 之前）；冲突分支只提示冲突、不标已撤",
                okIdx >= 0 && elseConflictIdx > okIdx
                && markIdx > okIdx && markIdx < elseConflictIdx
                && markAsyncIdx > okIdx && markAsyncIdx < elseConflictIdx,
                $"ok={okIdx}, mark={markIdx}, markAsync={markAsyncIdx}, elseConflict={elseConflictIdx}");
            var dtoCs = Src(Path.Combine("DayManager.App", "Infrastructure", "ApiClientModels.cs"));
            check("P2-3 App 侧 UndoOutcome.Ok = UndoneCount > 0 && !HasConflicts（与仓库 UndoResult.Success 同口径；App DTO 没有 Success 属性，所以 UI 写 result.Ok）",
                dtoCs.Contains("public bool Ok => UndoneCount > 0 && !HasConflicts;"), null);

            // =====================================================================================
            // D. P2-5c：同批 CreatedAt 按 entries 顺序 +1 毫秒，撤销天然逆序（先 update 后 create）
            //    注：AppDbContext 把 DateTimeOffset 存成 Unix 毫秒（INTEGER），+1 tick 会被截掉；
            //    只有 +1ms 能让落库值严格递增（详见 ActionLogRepository.LogBatchAsync 注释）。
            // =====================================================================================
            // create A → update A（重命名）两条同批：撤销必须先回滚 update、再删 create。
            // （不用 set_status done 做这条：快照 ApplyTo 有意不删 StartedAt，"新建→立刻完成"撤销时
            //   StartedAt 回不到 null 会判冲突——那是旧有口径；真实 AI 批次里模型也无法在同一批里
            //   知道刚 create 出来的新 id 再 update 它。）
            var a0 = await repo.AddAsync("P2-5c-先建后改", t0.AddMinutes(30));
            var a1 = ItemSnapshot.From(a0);
            var a1After = (await repo.RenameAsync(a0.Id, "P2-5c-先建后改-已改名"))!;
            var a2 = ItemSnapshot.From(a1After);
            var orderBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, a0.Id, null,
                    System.Text.Json.JsonSerializer.Serialize(a1)),
                new ActionLogRepository.ActionEntry(ActionType.Update, a0.Id,
                    System.Text.Json.JsonSerializer.Serialize(a1),
                    System.Text.Json.JsonSerializer.Serialize(a2))
            }, "P2-5c-先建后改");
            var orderRows = await LogsOf(orderBatch);
            var batchesD = await logs.GetUndoableBatchesAsync(100);
            check("P2-5c LogBatchAsync：同批两条 CreatedAt 严格递增、相差 1ms（now+1ms、now+2ms；库按 Unix 毫秒存，tick 级会被截掉），按时间升序读回 = entries 顺序 [Create, Update]",
                orderRows.Count == 2
                && orderRows[0].Action == ActionType.Create && orderRows[1].Action == ActionType.Update
                && orderRows[1].CreatedAt > orderRows[0].CreatedAt
                && (orderRows[1].CreatedAt - orderRows[0].CreatedAt) == TimeSpan.FromMilliseconds(1),
                $"deltaMs={(orderRows.Count == 2 ? (orderRows[1].CreatedAt - orderRows[0].CreatedAt).TotalMilliseconds : -1)}");
            var orderBatchRow = batchesD.FirstOrDefault(x => x.BatchId == orderBatch);
            check("P2-5c GetUndoableBatches：批次 CreatedAt = Min(日志 CreatedAt)（= 第一条 now+1ms），EntryCount=2",
                orderBatchRow is not null && orderBatchRow.EntryCount == 2
                && orderBatchRow.CreatedAt == orderRows[0].CreatedAt,
                $"batchCreated={orderBatchRow?.CreatedAt:O}, first={orderRows[0].CreatedAt:O}");

            var orderUndo = await logs.UndoBatchAsync(orderBatch);
            var aDeleted = await Reload(a0.Id);
            var aRow = await ReloadIncludingDeleted(a0.Id);
            var orderRowsAfter = await LogsOf(orderBatch);
            check("P2-5c 同批「create A → update A(改名)」撤销：先回滚 update 再删 create → Success、UndoneCount=2、无冲突；A 不存在（软删墓碑），标题回到创建时",
                orderUndo.Success && orderUndo.UndoneCount == 2 && !orderUndo.HasConflicts && orderUndo.Conflicts.Count == 0
                && aDeleted is null && aRow is not null && aRow.DeletedAt is not null
                && aRow.Title == "P2-5c-先建后改" && aRow.Status == ItemStatus.Pending
                && orderRowsAfter.All(x => x.UndoneAt is not null),
                $"{orderUndo.Message}; conflicts={orderUndo.Conflicts.Count}; deletedAt={aRow?.DeletedAt:O}; title={aRow?.Title}; status={aRow?.Status}");

            // 三条同批：create B → update B(改名) → update B(标重要)；逆序撤完 B 也不存在、无冲突。
            var b0 = await repo.AddAsync("P2-5c-三条", t0.AddMinutes(30));
            var b1 = ItemSnapshot.From(b0);
            var b1After = (await repo.RenameAsync(b0.Id, "P2-5c-三条-改名"))!;
            var b2 = ItemSnapshot.From(b1After);
            var b2After = (await repo.SetPriorityAsync(b0.Id, Priority.High))!;
            var b3 = ItemSnapshot.From(b2After);
            var threeBatch = await logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, b0.Id, null,
                    System.Text.Json.JsonSerializer.Serialize(b1)),
                new ActionLogRepository.ActionEntry(ActionType.Update, b0.Id,
                    System.Text.Json.JsonSerializer.Serialize(b1),
                    System.Text.Json.JsonSerializer.Serialize(b2)),
                new ActionLogRepository.ActionEntry(ActionType.Update, b0.Id,
                    System.Text.Json.JsonSerializer.Serialize(b2),
                    System.Text.Json.JsonSerializer.Serialize(b3))
            }, "P2-5c-三条");
            var threeRows = await LogsOf(threeBatch);
            var threeUndo = await logs.UndoBatchAsync(threeBatch);
            var bDeleted = await Reload(b0.Id);
            var bRow = await ReloadIncludingDeleted(b0.Id);
            check("P2-5c 三条同批（create→改名→标重要）撤销：CreatedAt 三条严格递增（各差 1ms），逆序撤完 Success、UndoneCount=3、无冲突；B 软删、标题/优先级回创建时",
                threeRows.Count == 3
                && threeRows[1].CreatedAt > threeRows[0].CreatedAt && threeRows[2].CreatedAt > threeRows[1].CreatedAt
                && (threeRows[1].CreatedAt - threeRows[0].CreatedAt) == TimeSpan.FromMilliseconds(1)
                && (threeRows[2].CreatedAt - threeRows[1].CreatedAt) == TimeSpan.FromMilliseconds(1)
                && threeUndo.Success && threeUndo.UndoneCount == 3 && threeUndo.Conflicts.Count == 0
                && bDeleted is null && bRow is not null && bRow.DeletedAt is not null
                && bRow.Title == "P2-5c-三条" && bRow.Priority == Priority.Normal && bRow.Status == ItemStatus.Pending,
                $"{threeUndo.Message}; conflicts={threeUndo.Conflicts.Count}; deltas={(threeRows.Count == 3 ? $"{threeRows[1].CreatedAt - threeRows[0].CreatedAt},{threeRows[2].CreatedAt - threeRows[1].CreatedAt}" : "n/a")}");

            // =====================================================================================
            // E. P2-5b：没有实际写入时 BatchId=null（不把传入的 sharedBatch 原样回传 → 幽灵批）
            // =====================================================================================
            var ghostBatch = Guid.NewGuid();
            var (ghostOuts, ghostRet) = await tools.ExecuteAsync(new[]
            {
                new AiAction { Op = "update_item", Id = Guid.NewGuid(), Title = "幽灵-改不存在" },
                new AiAction { Op = "set_status", Id = Guid.NewGuid(), Status = "done" },
                new AiAction { Op = "delete_item", Id = Guid.NewGuid() },
                new AiAction { Op = "create_item", Title = "幽灵-坏日期", DueDate = "not-a-date" },
                new AiAction { Op = "bogus_op", Title = "幽灵-未知操作" }
            }, "P2-5b-全失败混批", batchId: ghostBatch);
            check("P2-5b ItemTools 全失败 + 传入 sharedBatch → 返回 BatchId=null（不原样回传）；outcomes 全 Fail；库里 0 条该批日志、GetUndoableBatches 无空批",
                ghostOuts.Count == 5 && ghostOuts.All(o => !o.Ok) && ghostRet is null
                && (await LogsOf(ghostBatch)).Count == 0
                && !(await logs.GetUndoableBatchesAsync(100)).Any(x => x.BatchId == ghostBatch),
                $"ret={ghostRet}; outs={ghostOuts.Count(o => !o.Ok)}/{ghostOuts.Count} fail");

            var emptyShared = Guid.NewGuid();
            var (emptyOuts, emptyRet) = await tools.ExecuteAsync(Array.Empty<AiAction>(), "P2-5b-空动作", batchId: emptyShared);
            check("P2-5b ItemTools 空动作列表 + 传入 sharedBatch → outcomes 空、BatchId=null；无日志",
                emptyOuts.Count == 0 && emptyRet is null && (await LogsOf(emptyShared)).Count == 0, null);

            var mixedShared = Guid.NewGuid();
            var (mixedOuts, mixedRet) = await tools.ExecuteAsync(new[]
            {
                new AiAction { Op = "create_item", Title = "P2-5b-混批有效", Date = Day(day0) },
                new AiAction { Op = "update_item", Id = Guid.NewGuid(), Title = "P2-5b-混批无效" }
            }, "P2-5b-部分成功", batchId: mixedShared);
            var mixedLogs = await LogsOf(mixedShared);
            check("P2-5b ItemTools 部分成功 + 传入 sharedBatch → 返回同一个 batchId；只记成功的那 1 条（Create），失败的不进日志/可撤批",
                mixedOuts.Count == 2 && mixedOuts[0].Ok && !mixedOuts[1].Ok
                && mixedRet == mixedShared
                && mixedLogs.Count == 1 && mixedLogs[0].BatchId == mixedShared && mixedLogs[0].Action == ActionType.Create,
                $"ret={mixedRet}; logs={mixedLogs.Count}");

            var (freshOuts, freshRet) = await tools.ExecuteAsync(new[]
            {
                new AiAction { Op = "create_item", Title = "P2-5b-自动批", Date = Day(day0) }
            }, "P2-5b-未传批号");
            var freshLogs = freshRet is { } freshId ? await LogsOf(freshId) : new List<ActionLog>();
            check("P2-5b ItemTools 有实际改动、未传 batchId → 自动生成非空 BatchId（≠ shared），日志 1 条且可撤",
                freshOuts.Count == 1 && freshOuts[0].Ok && freshRet is not null && freshRet != mixedShared
                && freshLogs.Count == 1 && freshLogs[0].Action == ActionType.Create
                && (await logs.GetUndoableBatchesAsync(100)).Any(x => x.BatchId == freshRet),
                $"ret={freshRet}; logs={freshLogs.Count}");

            var toolsCs = Src(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.cs"));
            check("P2-5b 接线 ItemTools.ExecuteAsync：entries.Count == 0 时 return (outcomes, null)；只有 entries>0 才 LogBatchAsync 并返回其批号",
                toolsCs.Contains("if (entries.Count == 0)")
                && Regex.IsMatch(toolsCs, "if \\(entries\\.Count == 0\\)\\s*\\{[^}]*return \\(outcomes, null\\);\\s*\\}")
                && toolsCs.Contains("var logged = await _logs.LogBatchAsync(ActionActor.Ai, entries, summary, ct, batchId);")
                && toolsCs.Contains("return (outcomes, logged);"), null);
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
