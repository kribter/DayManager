// 2026-12-23 晚「计时 / 先做 10 分钟 / 忘停保护」接回（设计稿 2026-12-23-计时与先做10分钟-接回设计稿.md）。
//
// 分四段：
//   A. 真仓储 + 临时库：EnsureCountingAsync 的五种状态（Pending / 暂停 / 在走 / Done / Skipped / Abandoned）、
//      ToggleStartPause / ToggleDone 旧行为、AutoPause → 继续、4h 规则（RunawayDecider 纯函数）。
//   B. 真 ItemTools + 临时库：AI set_status in_progress = 开始计时；已了结不复活；其他状态旧行为。
//   C. App 侧源码断言（去掉注释后）：VM / XAML / FocusSession / 通知 / 菜单 / 到点提醒 / 忘停 / 没接回的没露头。
//   D. API 源码断言：ItemTools.Handlers 与 /api/items/{id}/status 的 InProgress 分支。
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
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Timer;
using DayManager.Data.Common;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.SmokeTest;

internal static class Fix20261223TimerRestore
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

    // 去掉 C# 注释：负向断言（「不再包含 …」）不能被注释里的旧代码/说明文字误导。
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

    // XAML 去掉 XML 注释：注释里写着旧绑定也不算数。
    private static string ReadXaml(string srcRoot, string rel)
    {
        var full = Path.Combine(srcRoot, rel);
        if (!File.Exists(full))
        {
            return string.Empty;
        }

        var code = File.ReadAllText(full);
        return Regex.Replace(code, @"<!--.*?-->", string.Empty, RegexOptions.Singleline);
    }

    private static string Region(string code, string startMarker, string endMarker)
    {
        var i = code.IndexOf(startMarker, StringComparison.Ordinal);
        if (i < 0)
        {
            return string.Empty;
        }

        var j = code.IndexOf(endMarker, i + startMarker.Length, StringComparison.Ordinal);
        return j < 0 ? code[i..] : code[i..j];
    }

    private static bool Near(DateTimeOffset? value, DateTimeOffset anchor, int seconds = 15) =>
        value is { } v && (v - anchor).Duration() <= TimeSpan.FromSeconds(seconds);

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"dm-fix-timer-{Guid.NewGuid():N}.db");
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
            var t0 = DateTimeOffset.Now;

            async Task<Item?> Reload(Guid id) => await repo.GetByIdAsync(id);

            async Task<List<WorkSegment>> Segs(Guid id)
            {
                await using var db = factory.CreateDbContext();
                return await db.WorkSegments.AsNoTracking().Where(x => x.ItemId == id)
                    .OrderBy(x => x.StartAt).ToListAsync();
            }

            async Task<int> OpenSegCount(Guid id) => (await Segs(id)).Count(x => x.EndAt is null);

            async Task<(ActionOutcome O, Item? I)> RunTool(AiAction a)
            {
                var (outs, _) = await tools.ExecuteAsync(new[] { a }, "fix-timer");
                var o = outs[0];
                return (o, o.Id is { } oid ? await repo.GetByIdAsync(oid) : null);
            }

            // =====================================================================================
            // A. 仓储 EnsureCountingAsync（真仓储 + 临时库）
            // =====================================================================================
            Console.WriteLine("  --- T-A：EnsureCountingAsync（进行中 = 开始计时 的统一入口）---");

            // ---- T-01：Pending → InProgress + StartedAt/RunningSince + 开一段 ----
            var e1 = await repo.AddAsync("T-01-待办开始计时", t0.AddMinutes(30));
            var beforeE1 = DateTimeOffset.Now.AddSeconds(-10);
            var r1 = await repo.EnsureCountingAsync(e1.Id);
            var afterE1 = DateTimeOffset.Now.AddSeconds(10);
            var e1R = (await Reload(e1.Id))!;
            var e1Segs = await Segs(e1.Id);
            check("T-01 EnsureCounting(Pending)：→ InProgress；StartedAt/RunningSince 写入（同一时刻≈now）；AutoStoppedAt/CompletedAt/ActualMinutes 不变；开 1 段且段起点=RunningSince",
                r1 is not null && e1R.Status == ItemStatus.InProgress
                && Near(e1R.StartedAt, beforeE1, 20) && e1R.StartedAt <= afterE1
                && Near(e1R.RunningSince, beforeE1, 20) && e1R.RunningSince <= afterE1
                && e1R.StartedAt == e1R.RunningSince
                && e1R.AutoStoppedAt is null && e1R.CompletedAt is null && e1R.ActualMinutes is null
                && e1Segs.Count == 1 && e1Segs[0].EndAt is null
                && (e1Segs[0].StartAt - e1R.RunningSince!.Value).Duration() <= TimeSpan.FromSeconds(1),
                $"status={e1R.Status}; started={e1R.StartedAt}; running={e1R.RunningSince}; segs={e1Segs.Count}");

            // ---- T-02：已在计时（在走）→ 什么都不改：字段、版本、段数都不动 ----
            var e2Before = (await Reload(e1.Id))!;
            var e2SegsBefore = await Segs(e1.Id);
            var r2 = await repo.EnsureCountingAsync(e1.Id);
            var e2After = (await Reload(e1.Id))!;
            var e2SegsAfter = await Segs(e1.Id);
            check("T-02 EnsureCounting(在走)：原样返回；StartedAt/RunningSince/UpdatedAt/Version 不变；不写库；总段数不变、仍 1 段在走（不重复开段）",
                r2 is not null
                && e2After.Status == ItemStatus.InProgress
                && e2After.StartedAt == e2Before.StartedAt
                && e2After.RunningSince == e2Before.RunningSince
                && e2After.UpdatedAt == e2Before.UpdatedAt
                && e2After.Version == e2Before.Version
                && e2SegsAfter.Count == e2SegsBefore.Count && e2SegsAfter.Count == 1
                && (await OpenSegCount(e1.Id)) == 1,
                $"ver {e2Before.Version}->{e2After.Version}; running {e2Before.RunningSince}->{e2After.RunningSince}; segs {e2SegsBefore.Count}->{e2SegsAfter.Count}");

            // ---- T-03：暂停中（InProgress + RunningSince=null）→ 继续：重设 RunningSince、保留 StartedAt、新开一段 ----
            var e3 = await repo.AddAsync("T-03-暂停继续", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(e3.Id);
            var e3Started = (await Reload(e3.Id))!.StartedAt;
            var e3FirstRun = (await Reload(e3.Id))!.RunningSince;
            await repo.ToggleStartPauseAsync(e3.Id); // 暂停
            var e3Paused = (await Reload(e3.Id))!;
            var r3 = await repo.EnsureCountingAsync(e3.Id);
            var e3After = (await Reload(e3.Id))!;
            var e3Segs = await Segs(e3.Id);
            check("T-03 EnsureCounting(暂停中)：继续走表——InProgress、RunningSince 重设为新时刻（≠ 暂停前那段）、StartedAt 保留；新开 1 段（总 2 段、1 段在走）",
                e3Paused.Status == ItemStatus.InProgress && e3Paused.RunningSince is null
                && r3 is not null && e3After.Status == ItemStatus.InProgress
                && e3After.StartedAt == e3Started
                && e3After.RunningSince is not null && e3After.RunningSince != e3FirstRun
                && Near(e3After.RunningSince, DateTimeOffset.Now)
                && e3Segs.Count == 2 && e3Segs.Count(x => x.EndAt is null) == 1
                && e3Segs.Count(x => x.EndAt is not null) == 1,
                $"started {e3Started}->{e3After.StartedAt}; running {e3FirstRun}->{e3After.RunningSince}; segs={e3Segs.Count}");

            // ---- T-04：被忘停保护自动停过（AutoStoppedAt 有值）→ 继续时清掉痕迹、重新计 ----
            var e4 = await repo.AddAsync("T-04-自动停后继续", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(e4.Id);
            var e4Run1 = (await Reload(e4.Id))!.RunningSince;
            var e4StopAt = e4Run1!.Value.AddHours(4);
            await repo.AutoPauseAsync(e4.Id, e4StopAt); // 系统替他停在 4h 那一刻
            var e4Stopped = (await Reload(e4.Id))!;
            var r4 = await repo.EnsureCountingAsync(e4.Id);
            var e4After = (await Reload(e4.Id))!;
            var e4Segs = await Segs(e4.Id);
            check("T-04 EnsureCounting(AutoPause 后继续)：AutoStoppedAt 清空；RunningSince 新值；StartedAt 保留；新开一段（旧段已收、1 段在走）",
                e4Stopped.AutoStoppedAt == e4StopAt && e4Stopped.RunningSince is null
                && r4 is not null && e4After.Status == ItemStatus.InProgress
                && e4After.AutoStoppedAt is null
                && e4After.RunningSince is not null && e4After.RunningSince != e4Run1
                && e4After.StartedAt == e4Stopped.StartedAt
                && e4Segs.Count == 2 && e4Segs.Count(x => x.EndAt is null) == 1,
                $"autoStopped {e4Stopped.AutoStoppedAt}->{e4After.AutoStoppedAt}; running {e4After.RunningSince}; segs={e4Segs.Count}");

            // ---- T-05：改回待办（残留 AutoStoppedAt）→ 再次开始计时也清掉旧痕迹 ----
            var e5 = await repo.AddAsync("T-05-待办残留自动停", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(e5.Id);
            await repo.AutoPauseAsync(e5.Id, (await Reload(e5.Id))!.RunningSince!.Value.AddHours(4));
            await repo.SetStatusAsync(e5.Id, ItemStatus.Pending);
            var e5Pending = (await Reload(e5.Id))!;
            var r5 = await repo.EnsureCountingAsync(e5.Id);
            var e5After = (await Reload(e5.Id))!;
            check("T-05 EnsureCounting(待办但残留 AutoStoppedAt)：开表并清掉过期的「系统替我停」痕迹；StartedAt 保留首次值",
                e5Pending.Status == ItemStatus.Pending && e5Pending.AutoStoppedAt is not null
                && r5 is not null && e5After.Status == ItemStatus.InProgress
                && e5After.AutoStoppedAt is null && e5After.RunningSince is not null
                && e5After.StartedAt == e5Pending.StartedAt,
                $"pendingAuto={e5Pending.AutoStoppedAt}; afterAuto={e5After.AutoStoppedAt}");

            // ---- T-06/07/08：Done / Skipped / Abandoned → null，不复活、不改库、不开段 ----
            foreach (var (st, tag) in new[]
                     {
                         (ItemStatus.Done, "T-06"),
                         (ItemStatus.Skipped, "T-07"),
                         (ItemStatus.Abandoned, "T-08")
                     })
            {
                var it = await repo.AddAsync($"{tag}-{st}-不复活", t0.AddMinutes(30));
                await repo.SetStatusAsync(it.Id, st);
                var before = (await Reload(it.Id))!;
                var segsBefore = (await Segs(it.Id)).Count;
                var result = await repo.EnsureCountingAsync(it.Id);
                var after = (await Reload(it.Id))!;
                check($"{tag} EnsureCounting({st})：返回 null、不复活（状态/CompletedAt/SkippedAt/AbandonedAt/StartedAt/RunningSince/Version 全不变）、不产生段",
                    result is null && after.Status == st
                    && after.CompletedAt == before.CompletedAt && after.SkippedAt == before.SkippedAt
                    && after.AbandonedAt == before.AbandonedAt
                    && after.StartedAt == before.StartedAt && after.RunningSince is null
                    && after.Version == before.Version
                    && (await Segs(it.Id)).Count == segsBefore,
                    $"status={after.Status}; running={after.RunningSince}; segs={segsBefore}->{(await Segs(it.Id)).Count}");
            }

            // ---- T-09：不存在 → null；已软删 Pending → null（全局过滤器挡住） ----
            var e9Missing = await repo.EnsureCountingAsync(Guid.NewGuid());
            var e9 = await repo.AddAsync("T-09-软删不复活", t0.AddMinutes(30));
            await repo.SoftDeleteAsync(e9.Id);
            var e9Result = await repo.EnsureCountingAsync(e9.Id);
            await using (var db = factory.CreateDbContext())
            {
                var e9Raw = await db.Items.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == e9.Id);
                var e9Segs = await db.WorkSegments.CountAsync(x => x.ItemId == e9.Id);
                check("T-09 EnsureCounting(不存在 / 已软删)：返回 null、不复活、不开段",
                    e9Missing is null && e9Result is null
                    && e9Raw.Status == ItemStatus.Pending && e9Raw.RunningSince is null && e9Raw.StartedAt is null
                    && e9Segs == 0,
                    $"missing={(e9Missing is null)}; softDeleted={(e9Result is null)}; status={e9Raw.Status}; segs={e9Segs}");
            }

            // ---- T-10：ToggleStartPause 旧行为（启动 / 暂停 / 继续 / 了结不动） ----
            Console.WriteLine("  --- T-B：ToggleStartPause / ToggleDone 旧行为仍对 ---");

            var t10 = await repo.AddAsync("T-10-点卡片启停", t0.AddMinutes(30));
            await repo.ToggleStartPauseAsync(t10.Id);
            // 比较一律用回读值：SQLite 存的时间戳精度比内存里的 DateTimeOffset.Now 粗，
            // 拿内存值和回读值做 == 会偶发不等。
            var t10Started = (await Reload(t10.Id))!;
            var t10Segs1 = await Segs(t10.Id);
            check("T-10a ToggleStartPause(Pending)=启动：InProgress、StartedAt/RunningSince 写入、开 1 段；AutoStoppedAt 清空",
                t10Started is { Status: ItemStatus.InProgress, RunningSince: not null, StartedAt: not null }
                && t10Started.AutoStoppedAt is null
                && t10Segs1.Count == 1 && t10Segs1[0].EndAt is null
                && Near(t10Started.RunningSince, DateTimeOffset.Now)
                && (t10Segs1[0].StartAt - t10Started.RunningSince!.Value).Duration() <= TimeSpan.FromSeconds(1),
                $"status={t10Started?.Status}; running={t10Started?.RunningSince}; segs={t10Segs1.Count}");

            var t10StartAt = t10Started!.StartedAt;
            var t10Run = t10Started!.RunningSince;
            await repo.ToggleStartPauseAsync(t10.Id);
            var t10Paused = (await Reload(t10.Id))!;
            var t10Segs2 = await Segs(t10.Id);
            check("T-10b ToggleStartPause(在走)=暂停：状态仍 InProgress、RunningSince 清空、段全部收尾（0 段在走）、StartedAt 保留",
                t10Paused is { Status: ItemStatus.InProgress, RunningSince: null }
                && t10Paused.StartedAt == t10StartAt
                && t10Segs2.Count == 1 && t10Segs2.Count(x => x.EndAt is null) == 0,
                $"status={t10Paused?.Status}; running={t10Paused?.RunningSince}; open={t10Segs2.Count(x => x.EndAt is null)}");

            await repo.ToggleStartPauseAsync(t10.Id);
            var t10Resumed = (await Reload(t10.Id))!;
            var t10Segs3 = await Segs(t10.Id);
            check("T-10c ToggleStartPause(暂停)=继续：RunningSince 重设为新时刻（≠ 上一段）、StartedAt 保留、新开第 2 段（1 段在走）",
                t10Resumed is { Status: ItemStatus.InProgress, RunningSince: not null }
                && t10Resumed.RunningSince != t10Run
                && t10Resumed.StartedAt == t10StartAt
                && t10Segs3.Count == 2 && t10Segs3.Count(x => x.EndAt is null) == 1,
                $"running {t10Run}->{t10Resumed?.RunningSince}; segs={t10Segs3.Count}");

            var t10Done = await repo.AddAsync("T-10d-了结不动", t0.AddMinutes(30));
            await repo.SetStatusAsync(t10Done.Id, ItemStatus.Done);
            var t10DoneBefore = (await Reload(t10Done.Id))!;
            var t10DoneAfter = await repo.ToggleStartPauseAsync(t10Done.Id);
            var t10Aban = await repo.AddAsync("T-10e-放弃不动", t0.AddMinutes(30));
            await repo.SetStatusAsync(t10Aban.Id, ItemStatus.Abandoned);
            var t10AbanBefore = (await Reload(t10Aban.Id))!;
            var t10AbanAfter = await repo.ToggleStartPauseAsync(t10Aban.Id);
            check("T-10d ToggleStartPause(Done / Abandoned)：原样返回、不开表、不开段",
                t10DoneAfter is not null && t10DoneAfter.Status == ItemStatus.Done && t10DoneAfter.RunningSince is null
                && t10DoneAfter.Version == t10DoneBefore.Version
                && t10AbanAfter is not null && t10AbanAfter.Status == ItemStatus.Abandoned && t10AbanAfter.RunningSince is null
                && t10AbanAfter.Version == t10AbanBefore.Version
                && (await Segs(t10Done.Id)).Count == 0 && (await Segs(t10Aban.Id)).Count == 0,
                $"done={t10DoneAfter?.Status}; aban={t10AbanAfter?.Status}");

            var t10g = await repo.AddAsync("T-10f-勾完成结账", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(t10g.Id);
            var t10gRun = (await Reload(t10g.Id))!.RunningSince;
            var t10gDone = await repo.ToggleDoneAsync(t10g.Id);
            var t10gSegs = await Segs(t10g.Id);
            check("T-10e 勾完成：RunningSince 结清、CompletedAt/StartedAt 写入、段收尾（0 段在走）——完成后照旧显示「用了 N 分钟 · 完成于 HH:mm」的数据源",
                t10gDone is { Status: ItemStatus.Done, RunningSince: null, CompletedAt: not null, StartedAt: not null }
                && t10gRun is not null
                && t10gSegs.Count == 1 && t10gSegs[0].EndAt is not null,
                $"status={t10gDone?.Status}; running={t10gDone?.RunningSince}; open={t10gSegs.Count(x => x.EndAt is null)}");

            // ---- T-11：4h 规则（RunawayDecider 纯函数，旧规则照旧） ----
            Console.WriteLine("  --- T-C：忘停保护 4h 规则 ---");
            var t11Start = DateTimeOffset.Now.AddHours(-4);
            var t11Ctx = new RunawayContext { Now = t11Start.AddHours(4), SegmentStart = t11Start };
            var ask = RunawayDecider.Decide(t11Ctx);
            var stopAt = RunawayDecider.AutoStopAt(t11Ctx);
            var afterGraceAway = RunawayDecider.Decide(t11Ctx with
            {
                Now = t11Start.AddHours(4).AddMinutes(10),
                AskedAt = t11Start.AddHours(4),
                LastActivityAt = t11Start.AddHours(3).AddMinutes(20) // 最后一次活动在 4h 前 40 分钟 → 已离开 50 分钟
            });
            var afterGracePresent = RunawayDecider.Decide(t11Ctx with
            {
                Now = t11Start.AddHours(4).AddMinutes(10),
                AskedAt = t11Start.AddHours(4),
                LastActivityAt = t11Start.AddHours(4).AddMinutes(5) // 最近 5 分钟还有活动
            });
            var afterKeepGoing = RunawayDecider.Decide(t11Ctx with
            {
                Now = t11Start.AddHours(4).AddMinutes(10).AddHours(3),
                Checkpoint = t11Start.AddHours(4).AddMinutes(10), // 「还在做」→ 从回答那一刻重新计 4h
                LastActivityAt = t11Start.AddHours(4).AddMinutes(5)
            });
            check("T-11a 忘停规则：RunawayHours=4 / Grace=10 分钟 / AwayThreshold=30 分钟；满 4h → Ask；停表时刻 = 4h 那一刻（不是现在）",
                RunawayDecider.RunawayHours == 4
                && RunawayDecider.Grace == TimeSpan.FromMinutes(10)
                && RunawayDecider.AwayThreshold == TimeSpan.FromMinutes(30)
                && ask == RunawayAction.Ask && stopAt == t11Start.AddHours(4),
                $"hours={RunawayDecider.RunawayHours}; ask={ask}; stopAt={stopAt:O}");

            check("T-11b 忘停规则：问过 10 分钟没回应 + 30 分钟无活动 → AutoStop；人还在电脑前 → Reset；答过「还在做」后重新计 4h",
                afterGraceAway == RunawayAction.AutoStop
                && afterGracePresent == RunawayAction.Reset
                && afterKeepGoing == RunawayAction.None,
                $"away={afterGraceAway}; present={afterGracePresent}; keepGoing={afterKeepGoing}");

            // 自动停表的仓储口径：停在 4h 那一刻、记 AutoStoppedAt、结算 ActualMinutes、关段。
            var t11 = await repo.AddAsync("T-11c-自动停表", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(t11.Id);
            var t11Run = (await Reload(t11.Id))!.RunningSince!.Value;
            var t11Stop = t11Run.AddHours(4);
            var t11Stopped = await repo.AutoPauseAsync(t11.Id, t11Stop);
            var t11Segs = await Segs(t11.Id);
            check("T-11c AutoPauseAsync(停在 4h 那一刻)：RunningSince 清空、AutoStoppedAt=停止时刻、ActualMinutes=240、段 EndAt=停止时刻",
                t11Stopped is { RunningSince: null, AutoStoppedAt: not null }
                && (t11Stopped.AutoStoppedAt!.Value - t11Stop).Duration() < TimeSpan.FromSeconds(1)
                && t11Stopped.ActualMinutes == 240
                && t11Segs.Count == 1 && t11Segs[0].EndAt is not null
                && (t11Segs[0].EndAt!.Value - t11Stop).Duration() < TimeSpan.FromSeconds(1),
                $"autoStopped={t11Stopped?.AutoStoppedAt:O}; actual={t11Stopped?.ActualMinutes}; end={t11Segs.FirstOrDefault()?.EndAt:O}");

            // =====================================================================================
            // B. AI set_status in_progress = 开始计时（真 ItemTools + 真仓储 + 临时库）
            // =====================================================================================
            Console.WriteLine("  --- T-D：AI set_status in_progress / 其他状态 ---");

            // ---- T-12：Pending → Ok + 开表 ----
            var c12 = await repo.AddAsync("T-12-AI开始计时", t0.AddMinutes(30));
            var (o12, _) = await RunTool(new AiAction { Op = "set_status", Id = c12.Id, Status = "in_progress" });
            var c12R = (await Reload(c12.Id))!;
            var c12Segs = await Segs(c12.Id);
            check("T-12 ItemTools set_status in_progress(Pending)：Ok「改成 进行中」；→ InProgress + StartedAt/RunningSince + 1 段在走；CompletedAt/ActualMinutes 仍空",
                o12.Ok && o12.Detail == "改成 进行中" && o12.Id == c12.Id
                && c12R.Status == ItemStatus.InProgress
                && c12R.StartedAt is not null && c12R.RunningSince is not null
                && c12R.CompletedAt is null && c12R.ActualMinutes is null && c12R.AutoStoppedAt is null
                && c12Segs.Count == 1 && c12Segs[0].EndAt is null,
                $"{o12.Detail}; status={c12R.Status}; running={c12R.RunningSince}; segs={c12Segs.Count}");

            // ---- T-13：已在走 → Ok 且不重复开段、不改字段 ----
            var c13Before = (await Reload(c12.Id))!;
            var (o13, _) = await RunTool(new AiAction { Op = "set_status", Id = c12.Id, Status = "in_progress" });
            var c13After = (await Reload(c12.Id))!;
            var c13Segs = await Segs(c12.Id);
            check("T-13 ItemTools set_status in_progress(已在计时)：Ok；RunningSince/StartedAt/Version 原样；总段数仍 1（不重复开段）",
                o13.Ok && o13.Detail == "改成 进行中"
                && c13After.RunningSince == c13Before.RunningSince
                && c13After.StartedAt == c13Before.StartedAt
                && c13After.Version == c13Before.Version
                && c13Segs.Count == 1 && c13Segs.Count(x => x.EndAt is null) == 1,
                $"{o13.Detail}; segs={c13Segs.Count}");

            // ---- T-14：暂停中 → Ok 且继续（重设 RunningSince、开新段） ----
            var c14 = await repo.AddAsync("T-14-AI继续计时", t0.AddMinutes(30));
            await repo.EnsureCountingAsync(c14.Id);
            var c14FirstRun = (await Reload(c14.Id))!.RunningSince;
            var c14Started = (await Reload(c14.Id))!.StartedAt;
            await repo.ToggleStartPauseAsync(c14.Id);
            var (o14, _) = await RunTool(new AiAction { Op = "set_status", Id = c14.Id, Status = "in_progress" });
            var c14After = (await Reload(c14.Id))!;
            var c14Segs = await Segs(c14.Id);
            check("T-14 ItemTools set_status in_progress(暂停中)：Ok；继续走表——RunningSince 重设（≠ 旧段）、StartedAt 保留；新开第 2 段（1 段在走）",
                o14.Ok && o14.Detail == "改成 进行中"
                && c14After.Status == ItemStatus.InProgress
                && c14After.RunningSince is not null && c14After.RunningSince != c14FirstRun
                && c14After.StartedAt == c14Started
                && c14Segs.Count == 2 && c14Segs.Count(x => x.EndAt is null) == 1,
                $"{o14.Detail}; running {c14FirstRun}->{c14After.RunningSince}; segs={c14Segs.Count}");

            // ---- T-15：Done / Skipped / Abandoned → Fail 不复活 ----
            foreach (var (st, tag) in new[]
                     {
                         (ItemStatus.Done, "T-15a"),
                         (ItemStatus.Skipped, "T-15b"),
                         (ItemStatus.Abandoned, "T-15c")
                     })
            {
                var it = await repo.AddAsync($"{tag}-AI不复活", t0.AddMinutes(30));
                await repo.SetStatusAsync(it.Id, st);
                var before = (await Reload(it.Id))!;
                var (o, _) = await RunTool(new AiAction { Op = "set_status", Id = it.Id, Status = "in_progress" });
                var after = (await Reload(it.Id))!;
                var segs = await Segs(it.Id);
                check($"T-15 {tag} ItemTools set_status in_progress({st})：Fail（含「不能改回进行中」、不泄漏内部名/guid）；状态与时间戳不变、Version 不变、0 段",
                    !o.Ok && o.Id is null && o.Detail.Contains("不能改回进行中")
                    && !o.Detail.Contains("EnsureCounting") && !o.Detail.Contains("MarkInProgressOnly")
                    && !o.Detail.Contains("_items") && !o.Detail.Contains(it.Id.ToString())
                    && after.Status == st && after.Title == before.Title
                    && after.CompletedAt == before.CompletedAt && after.SkippedAt == before.SkippedAt
                    && after.AbandonedAt == before.AbandonedAt && after.StartedAt == before.StartedAt
                    && after.RunningSince is null && after.Version == before.Version
                    && segs.Count == 0,
                    $"{o.Detail}; status={after.Status}; segs={segs.Count}");
            }

            // ---- T-16：不存在 → Fail 用户可读 ----
            var missing16 = Guid.NewGuid();
            var (o16, _) = await RunTool(new AiAction { Op = "set_status", Id = missing16, Status = "in_progress" });
            check("T-16 ItemTools set_status in_progress(不存在)：Fail、含「不能改回进行中」、不泄漏 guid / 内部方法名",
                !o16.Ok && o16.Detail.Contains("不能改回进行中")
                && !o16.Detail.Contains(missing16.ToString())
                && !o16.Detail.Contains("EnsureCounting") && !o16.Detail.Contains("MarkInProgressOnly"),
                o16.Detail);

            // ---- T-17：其他状态仍走 SetStatusAsync 旧行为 ----
            var c17 = await repo.AddAsync("T-17-AI其他状态", t0.AddMinutes(30));
            var (o17d, _) = await RunTool(new AiAction { Op = "set_status", Id = c17.Id, Status = "done" });
            var c17d = (await Reload(c17.Id))!;
            var (o17p, _) = await RunTool(new AiAction { Op = "set_status", Id = c17.Id, Status = "pending" });
            var c17p = (await Reload(c17.Id))!;
            var (o17s, _) = await RunTool(new AiAction { Op = "set_status", Id = c17.Id, Status = "skipped", Reason = "今天有事" });
            var c17s = (await Reload(c17.Id))!;
            var (o17a, _) = await RunTool(new AiAction { Op = "set_status", Id = c17.Id, Status = "abandoned" });
            var c17a = (await Reload(c17.Id))!;
            check("T-17 set_status 其他状态旧行为不变：done→Ok/CompletedAt 写入；pending→Ok/CompletedAt 清；skipped+reason→Ok/SkipReason 写入；abandoned→Ok/AbandonedAt 写入；全程 0 段",
                o17d.Ok && o17d.Detail == "改成 已完成" && c17d.Status == ItemStatus.Done && c17d.CompletedAt is not null
                && o17p.Ok && o17p.Detail == "改成 未开始" && c17p.Status == ItemStatus.Pending && c17p.CompletedAt is null
                && o17s.Ok && o17s.Detail == "改成 今天跳过" && c17s.Status == ItemStatus.Skipped
                && c17s.SkipReason == "今天有事" && c17s.SkippedAt is not null
                && o17a.Ok && o17a.Detail == "改成 放弃" && c17a.Status == ItemStatus.Abandoned && c17a.AbandonedAt is not null
                && (await Segs(c17.Id)).Count == 0,
                $"{o17d.Detail}/{o17p.Detail}/{o17s.Detail}/{o17a.Detail}; segs={(await Segs(c17.Id)).Count}");

            // =====================================================================================
            // C. App 侧源码断言（去掉注释后）
            // =====================================================================================
            Console.WriteLine("  --- T-E：ItemViewModel / MainPage.xaml / MainViewModel ---");
            var srcRoot = FindSrcRoot();
            string Src(string rel) => srcRoot is null ? string.Empty : ReadSource(srcRoot, rel);
            string Xaml(string rel) => srcRoot is null ? string.Empty : ReadXaml(srcRoot, rel);

            check("T-18 找到 src 根（App / Api / Data / Core 源码可读）",
                srcRoot is not null
                && File.Exists(Path.Combine(srcRoot, "DayManager.App", "Modules", "Schedule", "MainPage.xaml"))
                && File.Exists(Path.Combine(srcRoot, "DayManager.Api", "Program.Endpoints.Items.cs")),
                srcRoot);

            // ---- ItemViewModel ----
            var ivm = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.cs"));
            var skin = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemViewModel.Skin.cs"));
            check("T-19 ItemViewModel.IsCounting 恢复旧式：Status == InProgress && RunningSince != null；不再是恒 false",
                Regex.IsMatch(ivm, @"public bool IsCounting =>\s*_item\.Status == ItemStatus\.InProgress && _item\.RunningSince is not null;")
                && !Regex.IsMatch(ivm, @"IsCounting\s*=>\s*false")
                && ivm.Contains("OnPropertyChanged(nameof(IsCounting))"),
                null);

            check("T-20 ItemViewModel.CanFocus 恢复旧判据：叶子 + 非守住类 + Pending/Skipped/InProgress + 非今天跳过",
                Regex.IsMatch(skin, @"CanFocus = ItemAxes\.IsLeaf\(_item\)\s*&& _item\.VerdictMode != VerdictMode\.Never\s*&& _item\.Status is ItemStatus\.Pending or ItemStatus\.Skipped or ItemStatus\.InProgress\s*&& !\(_item\.Status is ItemStatus\.Skipped && _isSkippedToday\);"),
                null);

            check("T-21 BuildSubtitle 恢复进行中分支：已进行 N 分钟 / 刚开始 / 累计 N 分钟 / 还没计时 / 超时自动停在 HH:mm",
                skin.Contains("else if (_item.Status == ItemStatus.InProgress)")
                && skin.Contains("parts.Add(elapsed > 0 ? $\"已进行 {elapsed} 分钟\" : \"刚开始\");")
                && skin.Contains("parts.Add(elapsed > 0 ? $\"累计 {elapsed} 分钟\" : \"还没计时\");")
                && skin.Contains("parts.Add($\"超时自动停在 {autoStopped:HH:mm}\");")
                && skin.Contains("if (_item.AutoStoppedAt?.ToLocalTime() is { } autoStopped)"),
                null);

            check("T-22 没把「未排」带回来：ItemViewModel.Skin 里 IsUnscheduled 仍恒 false；MainViewModel.Load 里 HasUnplaced/IsOverloaded 仍被压回 false、EnsureDayLoadAsync 仍 no-op",
                skin.Contains("IsUnscheduled = false;")
                && Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs")).Contains("public Task EnsureDayLoadAsync() => Task.CompletedTask;")
                && Regex.IsMatch(Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Load.cs")),
                    @"HasUnplaced = false;\s*UnplacedText = string\.Empty;\s*IsOverloaded = false;\s*OverloadText = string\.Empty;"),
                null);

            // ---- MainPage.xaml ----
            var mainXaml = Xaml(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml"));
            var tapPattern = @"<TapGestureRecognizer Command=""\{Binding Source=\{RelativeSource AncestorType=\{x:Type vm:MainViewModel\}\}, Path=ToggleStartPauseCommand\}""\s+CommandParameter=""\{Binding \.\}"" />\s*<PanGestureRecognizer PanUpdated=""OnCardPanUpdated"" />";
            check("T-23 MainPage.xaml：今天/常驻卡片（ItemRowTemplate）恢复 TapGestureRecognizer → ToggleStartPauseCommand，排在 PanGestureRecognizer 之前（旧版位置）",
                Regex.IsMatch(Region(mainXaml, "<DataTemplate x:Key=\"ItemRowTemplate\"", "<DataTemplate x:Key=\"CalendarEntryTemplate\""), tapPattern),
                null);

            var pageCode = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml.cs"));
            var menuCode = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemActionService.cs"));
            var pagingCode = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
            check("T-24 例行和接下来均可用菜单启动或暂停，主清单保留滑动",
                Regex.Matches(mainXaml, "Clicked=\"OpenRowMenu\"").Count == 2
                && pageCode.Contains("ShowActionsCommand.ExecuteAsync(row)") && pagingCode.Contains("ToggleStartPauseAsync, StartFocusAsync, ToggleCompleteAsync")
                && menuCode.Contains("item.CanStartPause") && mainXaml.Contains("OnCardPanUpdated"), null);

            check("T-25 MainPage.xaml：「正在做 / 到点了」那一行去掉 IsVisible=\"False\"，仍按 FocusSessions 逐条显示：正在做/剩 m:ss/停、PromptText、再来 10 分钟、今天先到这",
                Regex.IsMatch(mainXaml, @"<VerticalStackLayout Spacing=""6""\s+BindableLayout\.ItemsSource=""\{Binding FocusSessions\}"">")
                && mainXaml.Contains("RunningText") && mainXaml.Contains("PromptText")
                && mainXaml.Contains("EndFocusCommand") && mainXaml.Contains("ContinueFocusCommand")
                && mainXaml.Contains("再来 10 分钟") && mainXaml.Contains("今天先到这")
                && mainXaml.Contains("Text=\"停\""),
                null);

            check("T-26 MainPage.xaml：清单 10′ 按钮和菜单 IsVisible 仍绑 CanFocus、Command 仍绑 StartFocusCommand（2 处）",
                Regex.Matches(mainXaml, Regex.Escape("IsVisible=\"{Binding CanFocus}\"")).Count == 1
                && Regex.Matches(mainXaml, Regex.Escape("Path=StartFocusCommand")).Count == 1
                && menuCode.Contains("focus is not null && item.CanFocus") && menuCode.Contains("await focus(item)")
                && mainXaml.Contains("ToolTipProperties.Text=\"先做 10 分钟\""),
                $"canFocus={Regex.Matches(mainXaml, Regex.Escape("IsVisible=\"{Binding CanFocus}\"")).Count}");

            check("T-27 MainPage.xaml 没把别的也放出来：HasUnplaced / IsOverloaded / HasMissedStart 的提示条仍不在可见绑定里；项目组收起，统一处理浮层保持隐藏",
                !mainXaml.Contains("IsVisible=\"{Binding HasUnplaced}\"")
                && !mainXaml.Contains("IsVisible=\"{Binding IsOverloaded}\"")
                && !mainXaml.Contains("IsVisible=\"{Binding HasMissedStart}\"")
                && !mainXaml.Contains("{Binding ProjectGroups}")
                && !mainXaml.Contains("IsVisible=\"{Binding IsMissedOpen}\"")
                && mainXaml.Contains("MissedTonightCommand"), null);

            var mainCs = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainPage.xaml.cs"));
            check("T-28 MainPage.xaml.cs 没恢复 EnsureDayLoadAsync / 容量首问；OnAppearing 仍只 LoadCommand",
                !mainCs.Contains("EnsureDayLoadAsync")
                && mainCs.Contains("await _viewModel.LoadCommand.ExecuteAsync(null);"),
                null);

            // ---- MainViewModel ----
            var mvFocus = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Focus.cs"));
            var mvPaging = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
            var mvMain = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.cs"));
            var mvMissed = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Missed.cs"));

            check("T-29 MainViewModel：FocusSessions 恢复 _focus?.Sessions ?? _noFocusSessions；StartFocusAsync 恢复真实现（_focus.StartAsync → item.Update + UpdateSummary），不再 Task.CompletedTask",
                mvFocus.Contains("public ObservableCollection<FocusSession> FocusSessions => _focus?.Sessions ?? _noFocusSessions;")
                && mvFocus.Contains("var updated = await _focus.StartAsync(item.Id, item.Title);")
                && mvFocus.Contains("item.Update(updated);")
                && mvFocus.Contains("UpdateSummary();")
                && !mvFocus.Contains("StartFocusAsync(ItemViewModel item) => Task.CompletedTask"),
                null);

            var startPauseRegion = Region(mvPaging,
                "private async Task ToggleStartPauseAsync(ItemViewModel item)",
                "private async Task ShowActionsAsync(ItemViewModel item)");
            check("T-30 MainViewModel.ToggleStartPauseAsync 恢复真实现：SkippedItems 守卫 + _itemRepository.ToggleStartPauseAsync(item.Id) + item.Update + UpdateSummary；暂停分支（InProgress 且 RunningSince=null）收轮 _focus?.CancelForItem",
                startPauseRegion.Contains("SkippedItems.Contains(item)")
                && startPauseRegion.Contains("var updated = await _itemRepository.ToggleStartPauseAsync(item.Id);")
                && startPauseRegion.Contains("item.Update(updated);")
                && startPauseRegion.Contains("UpdateSummary();")
                && Regex.IsMatch(startPauseRegion, @"updated\.Status == ItemStatus\.InProgress && updated\.RunningSince is null")
                && startPauseRegion.Contains("_focus?.CancelForItem(item.Id);")
                && !mvPaging.Contains("ToggleStartPauseAsync(ItemViewModel item) => Task.CompletedTask"),
                null);

            var completeRegion = Region(mvPaging,
                "private async Task ToggleCompleteAsync(ItemViewModel item)",
                "private async Task DelayToTomorrowAsync(ItemViewModel item)");
            var delayRegion = Region(mvPaging,
                "private async Task DelayToTomorrowAsync(ItemViewModel item)",
                "private async Task UnskipAsync(ItemViewModel item)");
            var unskipRegion = Region(mvPaging,
                "private async Task UnskipAsync(ItemViewModel item)",
                "private async Task EditItemAsync(ItemViewModel item)");
            check("T-31 到点前了结/暂停的收轮接线：ToggleComplete（Done 时）收轮、DelayToTomorrow（跳过）收轮、Unskip（改回待办）收轮；都在改完状态之后",
                Regex.IsMatch(completeRegion, @"if \(updated\.Status == ItemStatus\.Done\)\s*\{\s*_focus\?\.CancelForItem\(item\.Id\);\s*\}")
                && completeRegion.IndexOf("_focus?.CancelForItem(item.Id);", StringComparison.Ordinal) > completeRegion.IndexOf("await _itemRepository.ToggleDoneAsync(item.Id);", StringComparison.Ordinal)
                && delayRegion.Contains("await _itemRepository.SetStatusAsync(item.Id, ItemStatus.Skipped, null);")
                && delayRegion.Contains("_focus?.CancelForItem(item.Id);")
                && unskipRegion.Contains("_focus?.CancelForItem(item.Id);")
                && mvMissed.Contains("_focus?.CancelForItem(row.Id);"),
                null);

            check("T-32 忘停/启动接线（MauiProgram，lead 的改动）：StartRunawayGuard(app.Services) + StartUsageTracking(app.Services) + SettleStaleTimers(app.Services) 都在；FocusSessionService / RunawayTimerGuard / ItemActionService 已注册；StartProactive / StartMissedStart / StartStandup / StartIntervention 未被启动",
                Src(Path.Combine("DayManager.App", "MauiProgram.cs")) is { } maui
                && maui.Contains("StartRunawayGuard(app.Services);")
                && maui.Contains("StartUsageTracking(app.Services);")
                && maui.Contains("SettleStaleTimers(app.Services);")
                && maui.Contains("AddSingleton<FocusSessionService>();")
                && maui.Contains("AddSingleton<RunawayTimerGuard>();")
                && maui.Contains("AddSingleton<ItemActionService>();")
                && !maui.Contains("StartProactive(app.Services)")
                && !maui.Contains("StartMissedStart(app.Services)")
                && !maui.Contains("StartStandup(app.Services)")
                && !maui.Contains("StartIntervention(app.Services)"),
                null);

            // =====================================================================================
            // D. FocusSession / FocusSessionService / 通知 / 菜单 / 到点提醒 / 忘停
            // =====================================================================================
            Console.WriteLine("  --- T-F：FocusSession / 通知 / 菜单 / 到点提醒 / 忘停 ---");

            // ---- FocusSessionService ----
            var fss = Src(Path.Combine("DayManager.App", "Modules", "Timer", "FocusSessionService.cs"));
            var fssStart = Region(fss, "public async Task<Item?> StartAsync", "public async Task EndAsync");
            var fssEnsureIdx = fssStart.IndexOf("var updated = await _items.EnsureCountingAsync(id);", StringComparison.Ordinal);
            var fssFallbackGetIdx = fssStart.IndexOf("var current = await _items.GetByIdAsync(id);", StringComparison.Ordinal);
            var fssFallbackSkipIdx = fssStart.IndexOf("current is not { Status: ItemStatus.Skipped }", StringComparison.Ordinal);
            var fssFallbackToggleIdx = fssStart.IndexOf("updated = await _items.ToggleStartPauseAsync(id);", StringComparison.Ordinal);
            var fssFallbackCheckIdx = fssStart.IndexOf("updated is null || updated.Status != ItemStatus.InProgress || updated.RunningSince is null", StringComparison.Ordinal);
            var fssNewSessionIdx = fssStart.IndexOf("new FocusSession(id, title, minutes, _items, _notifier, _chat, _drafts, _clock);", StringComparison.Ordinal);
            check("T-33 FocusSessionService.StartAsync：已有轮 → FinishNow 旧行为保留；否则 EnsureCountingAsync；null 时只对 Skipped（昨天跳过又回来）回读确认后退回 ToggleStartPauseAsync 并确认真的开表才开轮，其它 null → return null；之后才 new FocusSession + Sessions.Add；不再 MarkInProgressOnly",
                fssStart.Contains("existing.FinishNow();")
                && fssStart.Contains("var updated = await _items.EnsureCountingAsync(id);")
                && fssStart.Contains("if (updated is null)")
                && fssEnsureIdx >= 0 && fssFallbackGetIdx > fssEnsureIdx
                && fssFallbackSkipIdx > fssFallbackGetIdx && fssFallbackToggleIdx > fssFallbackSkipIdx
                && fssFallbackCheckIdx > fssFallbackToggleIdx && fssNewSessionIdx > fssFallbackCheckIdx
                && fssStart.IndexOf("existing.FinishNow();", StringComparison.Ordinal) < fssEnsureIdx
                && fssStart.Contains("if (current is not { Status: ItemStatus.Skipped })")
                && Regex.IsMatch(fssStart, @"if \(current is not \{ Status: ItemStatus\.Skipped \}\)\s*\{\s*return null;\s*\}")
                && Regex.IsMatch(fssStart, @"if \(updated is null \|\| updated\.Status != ItemStatus\.InProgress \|\| updated\.RunningSince is null\)\s*\{[^}]*return null;\s*\}")
                && fssStart.Contains("Sessions.Add(session);")
                && !fss.Contains("MarkInProgressOnly"),
                $"idx ensure={fssEnsureIdx} get={fssFallbackGetIdx} skip={fssFallbackSkipIdx} toggle={fssFallbackToggleIdx} check={fssFallbackCheckIdx} new={fssNewSessionIdx}");

            var fssCancel = Region(fss, "public void CancelForItem(Guid itemId)", "public void Continue(FocusSession session)");
            var fssEnd = Region(fss, "public async Task EndAsync(FocusSession session)", "public void CancelForItem(Guid itemId)");
            check("T-34 FocusSessionService：EndAsync 仍走 session.EndAsync → 移出集合 → Dispose；新增 CancelForItem = session.Cancel + 移出 + Dispose，不碰任务的表",
                fssEnd.Contains("await session.EndAsync();") && fssEnd.Contains("Sessions.Remove(session);") && fssEnd.Contains("session.Dispose();")
                && fssCancel.Contains("session.Cancel();") && fssCancel.Contains("Sessions.Remove(session);") && fssCancel.Contains("session.Dispose();")
                && fssCancel.Contains("Sessions.Where(s => s.ItemId == itemId).ToList()")
                && !fssCancel.Contains("ToggleStartPauseAsync"),
                null);

            // ---- 「昨天跳过又回来」：10′ 不能是死按钮（T-50/T-51/T-52） ----
            // 注：smoke 不引用 App（MAUI）工程，StartAsync 本身用源码断言（T-33）；这里用真仓储验证它依赖的两步：
            //   ① EnsureCountingAsync 对 Skipped 仍返回 null（AI/菜单/提醒/status 口径不变）；
            //   ② 回退的 ToggleStartPauseAsync 对 Skipped 能真的开表（与点卡片同一旧语义）；对 Done/Abandoned 不动。
            var sk50 = await repo.AddAsync("T-50-昨天跳过又回来", t0.AddMinutes(30));
            await repo.SetStatusAsync(sk50.Id, ItemStatus.Skipped);
            var sk50Before = (await Reload(sk50.Id))!;
            var ensure50 = await repo.EnsureCountingAsync(sk50.Id);
            var sk50AfterEnsure = (await Reload(sk50.Id))!;
            var fallback50 = await repo.ToggleStartPauseAsync(sk50.Id);
            var sk50After = (await Reload(sk50.Id))!;
            var sk50Segs = await Segs(sk50.Id);
            check("T-50 行为（Skipped 回来）：EnsureCountingAsync 仍返回 null、不复活（AI/菜单/提醒/status 口径不变）；回退的 ToggleStartPauseAsync 能开始计时——→ InProgress、StartedAt/RunningSince 写入、开 1 段在走（10′ 走回退后不是死按钮）",
                sk50Before.Status == ItemStatus.Skipped && sk50Before.RunningSince is null
                && ensure50 is null && sk50AfterEnsure.Status == ItemStatus.Skipped
                && sk50AfterEnsure.RunningSince is null && sk50AfterEnsure.Version == sk50Before.Version
                && fallback50 is not null
                && sk50After.Status == ItemStatus.InProgress
                && sk50After.StartedAt is not null && sk50After.RunningSince is not null
                && sk50Segs.Count == 1 && sk50Segs[0].EndAt is null,
                $"ensure={(ensure50 is null)}; status={sk50After.Status}; running={sk50After.RunningSince}; segs={sk50Segs.Count}");

            var sk51Results = new List<string>();
            var sk51Ok = true;
            foreach (var (st, tag) in new[] { (ItemStatus.Done, "Done"), (ItemStatus.Abandoned, "Abandoned") })
            {
                var it = await repo.AddAsync($"T-51-{tag}-回退也不复活", t0.AddMinutes(30));
                await repo.SetStatusAsync(it.Id, st);
                var before = (await Reload(it.Id))!;
                var ensure = await repo.EnsureCountingAsync(it.Id);
                var toggle = await repo.ToggleStartPauseAsync(it.Id);
                var after = (await Reload(it.Id))!;
                var segs = await Segs(it.Id);
                var ok = ensure is null && toggle is not null
                         && after.Status == st && after.RunningSince is null
                         && after.Version == before.Version
                         && segs.Count == 0;
                sk51Ok &= ok;
                sk51Results.Add($"{tag}: ensure={(ensure is null)}, status={after.Status}, running={(after.RunningSince is null ? "null" : "set")}, segs={segs.Count}");
            }
            check("T-51 行为（Done / Abandoned）：EnsureCountingAsync 返回 null；回退的 ToggleStartPauseAsync 也原样返回不开表（仍非 InProgress、无 RunningSince、0 段）→ StartAsync 的后置检查（Status != InProgress）会 return null，不开轮",
                sk51Ok, string.Join("; ", sk51Results));

            var ensureRegion = Region(Src(Path.Combine("DayManager.Data", "Modules", "Schedule", "ItemRepository.Timer.cs")),
                "public async Task<Item?> EnsureCountingAsync", "public async Task<Item?> ToggleStartPauseAsync");
            check("T-52 源码：EnsureCountingAsync 本身未改（仍只放行 Pending/InProgress，Skipped/Done/Abandoned → null）；Skipped 回退只加在 FocusSessionService.StartAsync——菜单 / 日程前提醒 / AI set_status / /status 都不走 ToggleStartPauseAsync、仍不复活 Skipped",
                ensureRegion.Contains("if (item.Status is not (ItemStatus.Pending or ItemStatus.InProgress))")
                && ensureRegion.Contains("return null;")
                && ensureRegion.Contains("if (item.Status == ItemStatus.InProgress && item.RunningSince is not null)")
                && !Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemActionService.cs")).Contains("ToggleStartPauseAsync")
                && !Src(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs")).Contains("ToggleStartPauseAsync")
                && !Src(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Handlers.cs")).Contains("ToggleStartPauseAsync")
                && !Src(Path.Combine("DayManager.Api", "Program.Endpoints.Items.cs")).Contains("ToggleStartPauseAsync"),
                null);

            // ---- FocusSession.Finish ----
            var fs = Src(Path.Combine("DayManager.App", "Modules", "Timer", "FocusSession.cs"));
            var fsFinish = Region(fs, "private void Finish()", "private void OnNotifierInvoked");
            var pIdx = fsFinish.IndexOf("PromptText = _drafts.Take(DraftKey(), Array.Empty<Item>())", StringComparison.Ordinal);
            var showIdx = fsFinish.IndexOf("_notifier.Show(NoticeId, \"10 分钟到了\", PromptText, NoticeKind.FocusDone);", StringComparison.Ordinal);
            var chatIdx = fsFinish.IndexOf("await _chat.AddAsync(ChatMessage.RoleAssistant, PromptText);", StringComparison.Ordinal);
            check("T-35 FocusSession.Finish：PromptText 先算好（AI 稿优先，旧本地兜底句「…最难的就是开头那一下」）→ 写进对话 → 通知标题「10 分钟到了」、正文 = PromptText、NoticeKind.FocusDone",
                fsFinish.Contains("_drafts.Take(DraftKey(), Array.Empty<Item>())")
                && fsFinish.Contains("最难的就是开头那一下")
                && pIdx >= 0 && chatIdx > pIdx && showIdx > chatIdx
                && fsFinish.Contains("IsFinished = true;")
                && fsFinish.Contains("RemainingText = \"0:00\";"),
                $"idx prompt={pIdx} chat={chatIdx} show={showIdx}");

            check("T-36 FocusSession.Finish 不再用干预那套/旧固定通知正文：Show 改用 FocusDone、不再写「{ItemTitle} —— 做完了就去打个勾」、不用 NoticeKind.Intervention",
                !fs.Contains("{ItemTitle} —— 做完了就去打个勾")
                && !fs.Contains("NoticeKind.Intervention")
                && !Regex.IsMatch(fsFinish, @"_notifier\.Show\(NoticeId, [^,]+,[^,]+\);")
                && Regex.IsMatch(fsFinish, @"_notifier\.Show\(NoticeId, ""10 分钟到了"", PromptText, NoticeKind\.FocusDone\);"),
                null);

            // ---- FocusSession 通知「打开」+ Cancel ----
            var fsCtor = Region(fs, "public FocusSession(", "public void Continue()");
            var fsCancel = Region(fs, "public void Cancel()", "private void StartRound()");
            var fsEnd = Region(fs, "public async Task EndAsync()", "public void Cancel()");
            var fsInvoked = Region(fs, "private void OnNotifierInvoked(string appId, NoticeAction action)", "private async Task OpenChatAsync()");
            var fsOpen = Region(fs, "private async Task OpenChatAsync()", "private void UpdateRemainingText()");
            var fsDispose = Region(fs, "public void Dispose()", "private void UpdateRemainingText()");
            check("T-37 到点通知「打开」：构造时订阅 _notifier.Invoked；按 appId==NoticeId 且 action==Open 过滤（知道了/正文 Dismissed 不做）；OpenChatAsync = Restore 窗口 + 侧边栏切 ChatPage（CurrentItem）；Dispose 退订",
                fsCtor.Contains("_notifier.Invoked += OnNotifierInvoked;")
                && fsInvoked.Contains("if (appId != NoticeId || action != NoticeAction.Open)")
                && fsInvoked.Contains("_ = Task.Run(OpenChatAsync);")
                && fsOpen.Contains("MauiProgram.Services.GetService<IWindowShell>()?.Restore();")
                && fsOpen.Contains("\"ChatPage\"") && fsOpen.Contains("shell.CurrentItem = chat;")
                && fsDispose.Contains("_notifier.Invoked -= OnNotifierInvoked;"),
                null);

            check("T-38 FocusSession.Cancel：停倒计时 + 退订 + Clear 通知 + 标记已取消；不调用 ToggleStartPauseAsync（不碰表、不触发到点）；OnTick/Finish 对已取消的轮有兜底；EndAsync 保留「RunningSince 非空才 ToggleStartPauseAsync」守卫",
                fsCancel.Contains("_cancelled = true;") && fsCancel.Contains("StopTimer();")
                && fsCancel.Contains("_notifier.Invoked -= OnNotifierInvoked;")
                && fsCancel.Contains("_notifier.Clear(NoticeId);")
                && !fsCancel.Contains("ToggleStartPauseAsync")
                && fs.Contains("private bool _cancelled;")
                && Regex.IsMatch(fs, @"if \(_cancelled\)\s*\{\s*return;\s*\}")
                && fsEnd.Contains("current is { Status: ItemStatus.InProgress, RunningSince: not null }")
                && fsEnd.Contains("await _items.ToggleStartPauseAsync(ItemId);")
                && fsEnd.Contains("_notifier.Clear(NoticeId);"),
                null);

            var fsTick = Region(fs, "private void OnTick(object? sender, EventArgs e)", "private async Task FinishWhenStillDoingAsync()");
            var fsGuard = Region(fs, "private async Task FinishWhenStillDoingAsync()", "private void WarmUpDraft()");
            check("T-49 到点兜底（覆盖 AI set_status / API / 大任务页等没收轮的路径）：OnTick 到点先 StopTimer 再 FinishWhenStillDoingAsync；库里仍 InProgress 且 RunningSince 非空才 Finish，否则 Cancel 静默收掉；查库失败仍照常到点",
                fsTick.Contains("StopTimer();") && fsTick.Contains("_ = FinishWhenStillDoingAsync();")
                && !fsTick.Contains("Finish();") // 旧版 OnTick 直接 Finish 的写法已去掉
                && fsGuard.Contains("var current = await _items.GetByIdAsync(ItemId);")
                && Regex.IsMatch(fsGuard, @"stillDoing = current is \{ Status: ItemStatus\.InProgress, RunningSince: not null \};")
                && fsGuard.Contains("if (stillDoing)")
                && fsGuard.Contains("Finish();")
                && fsGuard.Contains("Cancel();")
                && Regex.Matches(fsGuard, @"if \(_cancelled \|\| IsFinished\)\s*\{\s*return;\s*\}").Count == 2
                && fsGuard.Contains("CrashLogger.Write(\"专注到点前确认任务状态\", ex);")
                && fsGuard.Contains("stillDoing = true;")
                && fs.Contains("FinishNow() => Finish();"),
                null);

            // ---- ItemActionService ----
            var actions = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemActionService.cs"));
            var actionsCtor = Region(actions, "public ItemActionService(", "public async Task ShowMenuAsync");
            var actionsSwitch = Region(actions, "case MenuStartCounting:", "case \"标记完成\":");
            var actionsChoices = Region(actions, "private static List<string> BuildChoices", "private async Task<bool> MakeDailyAsync");
            var actionsSet = Region(actions, "private async Task SetStatusAsync(ItemViewModel item, ItemStatus status)", "private async Task<bool> StartCountingAsync");
            var actionsStart = Region(actions, "private async Task<bool> StartCountingAsync(ItemViewModel item)", "private async Task<bool> SkipAsync");
            var actionsSkip = Region(actions, "private async Task<bool> SkipAsync", "private async Task<bool> AbandonAsync");
            var actionsAbandon = Region(actions, "private async Task<bool> AbandonAsync", "private async Task<bool> EditStepAsync");
            var actionsDelete = Region(actions, "public async Task<bool> DeleteAsync(ItemViewModel item", "private static Page? CurrentPage");
            check("T-39 ItemActionService：「标记为进行中」改名「开始计时」；只给非容器 Pending（跳过/完成/放弃/进行中都不给）；case → StartCountingAsync → _items.EnsureCountingAsync；旧 MarkInProgressOnly 不再被调用",
                actions.Contains("private const string MenuStartCounting = \"开始计时\";")
                && actionsSwitch.Contains("changed = await StartCountingAsync(item);")
                && actionsChoices.Contains("choices.Add(MenuStartCounting);")
                && Regex.IsMatch(actionsChoices, @"if \(!isContainer && item\.Item\.Status == ItemStatus\.Pending\)")
                && actionsStart.Contains("var updated = await _items.EnsureCountingAsync(item.Id);")
                && !actions.Contains("MarkInProgressOnly")
                && !actions.Contains("标记为进行中"),
                null);

            check("T-40 ItemActionService 收轮接线：完成/改回待办（SetStatusAsync 后）收轮；跳过、放弃、删除（SoftDelete 后）收轮；ctor 可选注入 FocusSessionService（DI 自动解析，无环）",
                actionsCtor.Contains("FocusSessionService? focus = null") && actionsCtor.Contains("_focus = focus;")
                && actionsSet.Contains("_focus?.CancelForItem(item.Id);")
                && actionsSkip.Contains("_focus?.CancelForItem(item.Id);")
                && actionsAbandon.Contains("_focus?.CancelForItem(item.Id);")
                && actionsDelete.Contains("_focus?.CancelForItem(item.Id);")
                && actionsDelete.IndexOf("await _items.SoftDeleteAsync(item.Id);", StringComparison.Ordinal)
                    < actionsDelete.IndexOf("_focus?.CancelForItem(item.Id);", StringComparison.Ordinal),
                null);

            // ---- BeforeReminderService ----
            var br = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "BeforeReminderService.cs"));
            var brStart = Region(br, "case NoticeAction.Start:", "case NoticeAction.Delay:");
            check("T-41 日程前提醒「开始」= 开始计时：走 _items.EnsureCountingAsync(itemId)（不再 MarkInProgressOnly）；仍写 before=1、主线程发 ItemsChangedMessage；不复活 Done/Skipped/Abandoned 由仓储返回 null 保证",
                brStart.Contains("await _items.EnsureCountingAsync(itemId);")
                && !br.Contains("MarkInProgressOnly")
                && brStart.Contains("await _policy.SetAsync(BeforeKey(itemId), \"1\", PolicySource.User);")
                && brStart.Contains("MainThread.BeginInvokeOnMainThread(")
                && brStart.Contains("WeakReferenceMessenger.Default.Send(new ItemsChangedMessage())")
                && br.Contains("BeforeReminderRules.Decide(item.Status, startAt, now, alreadyBefore, delayAt)")
                && br.Contains("_notifier?.Show(tag, title, body, NoticeKind.UpcomingTask);"),
                null);

            // ---- NoticeKind / WindowsNotifier ----
            check("T-42 NoticeKind 新增 FocusDone（=6，独立于干预/Proactive/RunawayTimer）；枚举仍是 0..6",
                Enum.IsDefined(typeof(NoticeKind), NoticeKind.FocusDone)
                && (int)NoticeKind.FocusDone == 6
                && NoticeKind.FocusDone != NoticeKind.Intervention && NoticeKind.FocusDone != NoticeKind.Proactive
                && Enum.GetValues<NoticeKind>().Length == 7,
                string.Join(",", Enum.GetValues<NoticeKind>().Select(x => $"{x}={(int)x}")));

            var notifier = Src(Path.Combine("DayManager.App", "Platforms", "Windows", "WindowsNotifier.cs"));
            // 到 FocusDone 分支后面那套干预按钮（「5 分钟」）之前为止；不要用 "else\n"（文件是 CRLF）。
            var fdBranch = Region(notifier, "else if (kind == NoticeKind.FocusDone)", "new AppNotificationButton(\"5 分钟\")");
            check("T-43 WindowsNotifier.FocusDone：按钮「打开」(action=open → NoticeAction.Open) / 「知道了」(action=dismiss → NoticeAction.Dismissed)；不用干预那套（无 snooze/别再提）；Runaway 的还在做/已经停了按钮不变",
                fdBranch.Contains("new AppNotificationButton(\"打开\")")
                && fdBranch.Contains(".AddArgument(\"action\", \"open\")")
                && fdBranch.Contains("new AppNotificationButton(\"知道了\")")
                && fdBranch.Contains(".AddArgument(\"action\", \"dismiss\")")
                && !fdBranch.Contains("别再提") && !fdBranch.Contains("snooze")
                && notifier.Contains("\"dismiss\" => NoticeAction.Dismissed,")
                && notifier.Contains("\"open\" => NoticeAction.Open,")
                && notifier.Contains("new AppNotificationButton(\"还在做\")")
                && notifier.Contains("new AppNotificationButton(\"已经停了\")")
                && fdBranch.Contains("new AppNotificationButton(\"知道了\")"),
                null);

            // ---- RunawayTimerGuard ----
            var guard = Src(Path.Combine("DayManager.App", "Modules", "Timer", "RunawayTimerGuard.cs"));
            var guardCtor = Region(guard, "public RunawayTimerGuard(", "public void Start()");
            var guardAuto = Region(guard, "case RunawayAction.AutoStop:", "case RunawayAction.Reset:");
            var guardAsk = Region(guard, "case RunawayAction.Ask:", "private void UpdateStatusHint");
            var guardKeep = Region(guard, "case NoticeAction.KeepGoing:", "case NoticeAction.Stopped:");
            var guardStopped = Region(guard, "case NoticeAction.Stopped:", "private static void NotifyItemsChanged");
            var guardCancel = Region(guard, "private void CancelFocus(Guid itemId)", "public void Dispose()");
            check("T-44 RunawayTimerGuard：逻辑/文案/NoticePrefix/按钮解析不变（4h / AutoPauseAsync(…AutoStopAt(ctx)) / 还在做·已经停了 / KeepGoing 重置 Checkpoint）；只加可选 FocusSessionService? focus=null 与 CancelFocus（主线程 CancelForItem）",
                guardCtor.Contains("FocusSessionService? focus = null") && guardCtor.Contains("_focus = focus;")
                && guardAuto.Contains("await _items.AutoPauseAsync(item.Id, RunawayDecider.AutoStopAt(ctx));")
                && guardAuto.Contains("CancelFocus(item.Id);")
                && guardAsk.Contains("if (!shown)") && guardAsk.Contains("CancelFocus(item.Id);")
                && guardKeep.Contains("watch.Checkpoint = now;") && !guardKeep.Contains("CancelFocus")
                && guardStopped.Contains("await _items.AutoPauseAsync(itemId, now);") && guardStopped.Contains("CancelFocus(itemId);")
                && guardCancel.Contains("MainThread.BeginInvokeOnMainThread(() => _focus.CancelForItem(itemId));")
                && guard.Contains("public const string NoticePrefix = \"runaway.\";")
                && guard.Contains("await _items.GetRunningAsync();")
                && guard.Contains("Guid.TryParse(appId[NoticePrefix.Length..], out var itemId)")
                && guard.Contains("NoticeKind.RunawayTimer"),
                null);

            // ---- IItemStore / LocalItemStore ----
            var storeIface = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "IItemStore.cs"));
            var storeImpl = Src(Path.Combine("DayManager.App", "Modules", "Schedule", "LocalItemStore.cs"));
            check("T-45 IItemStore / LocalItemStore：新增 EnsureCountingAsync 声明并转发仓储；MarkInProgressOnlyAsync 保留（旧口径不删，但计时入口不再用）",
                storeIface.Contains("Task<Item?> EnsureCountingAsync(Guid id, CancellationToken ct = default);")
                && storeIface.Contains("Task<Item?> MarkInProgressOnlyAsync(Guid id, CancellationToken ct = default);")
                && Regex.IsMatch(storeImpl, @"public Task<Item\?> EnsureCountingAsync\(Guid id, CancellationToken ct = default\) =>\s*items\.EnsureCountingAsync\(id, ct\);")
                && Regex.IsMatch(storeImpl, @"public Task<Item\?> MarkInProgressOnlyAsync\(Guid id, CancellationToken ct = default\) =>\s*items\.MarkInProgressOnlyAsync\(id, ct\);"),
                null);

            // =====================================================================================
            // E. API 源码断言（ItemTools.Handlers / Program.Endpoints.Items）
            // =====================================================================================
            Console.WriteLine("  --- T-G：API 接线 ---");
            var handlers = Src(Path.Combine("DayManager.Api", "Modules", "Schedule", "ItemTools.Handlers.cs"));
            var inProgIdx = handlers.IndexOf("if (status.Value == ItemStatus.InProgress)", StringComparison.Ordinal);
            var countIdx = handlers.IndexOf("var counted = await _items.EnsureCountingAsync(action.Id.Value, ct);", StringComparison.Ordinal);
            var setIdx = handlers.IndexOf("var updated = await _items.SetStatusAsync(action.Id.Value, status.Value, action.Reason, ct);", StringComparison.Ordinal);
            check("T-46 ItemTools.Handlers：in_progress 分流到 _items.EnsureCountingAsync；null → 旧失败口径（含「不能改回进行中」）；成功 Ok「改成 进行中」；其他状态仍走 SetStatusAsync；不再有 MarkInProgressOnly",
                inProgIdx >= 0 && countIdx > inProgIdx && setIdx > countIdx
                && handlers.Contains("不能改回进行中")
                && handlers.Contains("return (Ok(op, counted.Id, counted.Title, $\"改成 {StatusName(status.Value)}\"), counted);")
                && !handlers.Contains("MarkInProgressOnly")
                && !handlers.Contains("SetStatusAsync(action.Id.Value, ItemStatus.InProgress"),
                $"idx={inProgIdx}/{countIdx}/{setIdx}");

            var ep = Src(Path.Combine("DayManager.Api", "Program.Endpoints.Items.cs"));
            var epBranch = ep.IndexOf("if (parsed.Value == ItemStatus.InProgress)", StringComparison.Ordinal);
            var epGet = ep.IndexOf("var existing = await items.GetByIdAsync(id, ct);", StringComparison.Ordinal);
            var epConflict = ep.IndexOf("if (existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress))", StringComparison.Ordinal);
            var epEnsure = ep.IndexOf("var counted = await items.EnsureCountingAsync(id, ct);", StringComparison.Ordinal);
            var epOk = ep.IndexOf("return Results.Ok(counted);", StringComparison.Ordinal);
            var epLatest = ep.IndexOf("var latest = await items.GetByIdAsync(id, ct);", StringComparison.Ordinal);
            var epSet = ep.IndexOf("var updated = await items.SetStatusAsync(id, parsed.Value, request.Reason, ct);", StringComparison.Ordinal);
            check("T-47 /api/items/{id}/status InProgress：先查 GetByIdAsync（无→404；非 Pending/InProgress→409 不复活）→ EnsureCountingAsync（Pending 开表 / 暂停中继续 / 已在计时原样不重复开段）→ Ok(counted)；null 再查最新给 404/409；不再有 `Ok(existing)` 跳过继续；其他状态仍 SetStatusAsync",
                epBranch >= 0 && epGet > epBranch && epConflict > epGet && epEnsure > epConflict
                && epOk > epEnsure && epLatest > epOk && epSet > epLatest
                && ep.Contains("Results.Conflict(new { error = \"这条已经完成 / 跳过 / 放弃了，不能改回进行中\" })")
                && ep.Contains("Results.NotFound(new { error = \"找不到这条记录\" })")
                && !ep.Contains("return Results.Ok(existing);")
                && !ep.Contains("MarkInProgressOnly")
                && ep.Contains("existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress)"),
                $"idx={epBranch}/{epGet}/{epConflict}/{epEnsure}/{epOk}/{epLatest}/{epSet}");

            Console.WriteLine("  --- T-H：到点收尾 / 提醒语 / 取消路径源码 ---");
            // 顺带确认到点通知的「打开」与 Proactive 的 OpenChatAsync 同款（窗口还原 + ChatPage），且 FocusSession 的 NoticeId 与 Show 的 appId 一致。
            check("T-48 到点通知 appId = NoticeId（\"focus.\" + ItemId:N），Show 用的就是这个 id，所以点「打开」时按 NoticeId 过滤能命中（同一轮）",
                fs.Contains("private string NoticeId => \"focus.\" + ItemId.ToString(\"N\");")
                && fs.Contains("_notifier.Show(NoticeId, \"10 分钟到了\", PromptText, NoticeKind.FocusDone);")
                && fs.Contains("if (appId != NoticeId || action != NoticeAction.Open)"),
                null);
        }
        finally
        {
            try
            {
                await using var cleanup = factory.CreateDbContext();
                await cleanup.Database.EnsureDeletedAsync();
            }
            catch
            {
                // 临时库清不掉不影响结果；不碰真实库。
            }

            try { File.Delete(dbPath); } catch { }
        }
    }
}
