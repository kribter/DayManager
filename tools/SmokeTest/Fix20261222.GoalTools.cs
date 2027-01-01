using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Common;
using DayManager.Data.Common;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Schedule;

namespace DayManager.SmokeTest;

/// <summary>
/// 2026-12-22 第一单（修稳）· GoalTools 包：
///   P1-A + N-1  BuildLine 路标带 id、标题不截断；query 文本 → set_goal_milestones round-trip
///   P1-F        所有 Fail 拆成「用户可读 Detail + 模型原文 ModelDetail」
///   P2-5a       set_goal_next_step 省略 notes/minutes 沿用旧值；显式 ""/0 清
///   P2-1        GoalWalkedStep.SourceItemId + 下一段快照；OnItemCompleted/OnItemUncompleted；取消勾回滚；手动「做完了」不误回滚
///   P2-2 / N-3  UI「排到…」复用 Pending/InProgress 的已排日程；新建时预填 notes（源码断言 + 仓储行为）
///
/// 行为测试全部跑在临时 SQLite 库上（不碰真库）；App 侧（SmokeTest 不引用 App 项目）用源码断言。
/// 文件由 lead 在 Program.cs 末尾调用：Fix20261222GoalTools.Run(Check)。
/// </summary>
internal static class Fix20261222GoalTools
{
    public static void Run(Action<string, bool, string?> check)
    {
        try
        {
            RunAsync(check).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            check("GoalTools 包测试执行未抛异常", false,
                ex.GetType().Name + ": " + ex.Message + " | " + (ex.StackTrace ?? "").Replace("\r", " ").Replace("\n", " "));
        }
    }

    private static async Task RunAsync(Action<string, bool, string?> check)
    {
        var src = FindSrc();
        string ReadSrc(string rel)
        {
            if (src is null) return "";
            var full = Path.Combine(src, rel);
            var dir = Path.GetDirectoryName(full);
            if (dir is null || !Directory.Exists(dir)) return "";
            var stem = Path.GetFileNameWithoutExtension(full);
            var ext = Path.GetExtension(full);
            var files = Directory.GetFiles(dir, stem + "*" + ext).OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
            return string.Join(Environment.NewLine, files.Select(File.ReadAllText));
        }

        // 临时库：优先放仓库 scratch/fix-goaltools/_tmp（本包写域；沙箱里子进程不一定写得进系统 Temp）；
        // 找不到仓库时退回系统临时目录。只建自己的临时库，绝不碰真库。
        var repoRoot = src is null ? null : Path.GetDirectoryName(src);
        var testDir = repoRoot is null
            ? Path.GetTempPath()
            : Path.Combine(repoRoot, "scratch", "fix-goaltools", "_tmp");
        Directory.CreateDirectory(testDir);
        var dbFile = Path.Combine(testDir, $"dm-smoke-fixtools-{Guid.NewGuid():N}.db");
        var fac = new FixGoalToolsFactory(dbFile);

        try
        {
            await using (var db0 = fac.CreateDbContext())
            {
                await db0.Database.EnsureCreatedAsync();
            }

            var repo = new ItemRepository(fac);
            var logs = new ActionLogRepository(fac);
            var goalRepo = new GoalRepository(fac, repo);
            var tools = new GoalTools(goalRepo, repo, logs);
            var today = DayBoundary.Resolve(DateTimeOffset.Now, 0);
            var dayA = today.AddDays(2);
            var dayB = today.AddDays(3);

            async Task<(ActionOutcome O, Guid? Batch)> ExecAsync(AiAction a, string summary = "fix-goaltools")
            {
                var (outs, batch) = await tools.ExecuteAsync(new[] { a }, summary);
                return (outs[0], batch);
            }

            async Task<Goal> GoalAsync(Guid id) => (await goalRepo.GetByIdAsync(id))!;

            async Task<Item?> ItemAsync(Guid id) => await repo.GetByIdAsync(id);

            async Task<string?> RawWalkedJsonAsync(Guid goalId)
            {
                await using var db = fac.CreateDbContext();
                return (await db.Projects.AsNoTracking().FirstAsync(x => x.Id == goalId)).GoalWalkedJson;
            }

            async Task<int> GoalItemRowsAsync(Guid goalId)
            {
                await using var db = fac.CreateDbContext();
                return await db.Items.CountAsync(x => x.ProjectId == goalId);
            }

            // 建一个带路标 + 下一段的目标，并把下一段排到 dayA 19:00；返回 (goalId, itemId)。
            async Task<(Guid GoalId, Guid ItemId)> NewScheduledAsync(string name, string stepTitle, string? notes, int? minutes)
            {
                var (c, _) = await ExecAsync(new AiAction
                {
                    Op = "create_goal", Title = name,
                    Milestones = new List<AiMilestone> { new() { Title = "第一站" }, new() { Title = "第二站" } },
                    NextStepTitle = stepTitle, NextStepNotes = notes, NextStepMinutes = minutes
                }, "建夹具目标");
                if (!c.Ok || c.Id is null)
                {
                    throw new InvalidOperationException("夹具 create_goal 失败：" + c.Detail);
                }

                var (s, _) = await ExecAsync(new AiAction
                {
                    Op = "schedule_next_step", Id = c.Id.Value,
                    Date = dayA.ToString("yyyy-MM-dd"), Time = "19:00"
                }, "排夹具下一段");
                if (!s.Ok || s.Id is null)
                {
                    throw new InvalidOperationException("夹具 schedule_next_step 失败：" + s.Detail);
                }

                return (c.Id.Value, s.Id.Value);
            }

            // ============================================================
            // 一、P1-A + N-1：BuildLine 路标带 id、不截断；round-trip 保 Done / Walked / 标题
            // ============================================================
            const string longTitle60 =
                "把文献综述里关于学习动机与自我效能感的两条主线分别整理成对照表并标注三条最关键的证据并写下自己的判断，再和同门讨论一次。";
            check("N-1 测试用长标题正好 60 字", longTitle60.Length == 60, $"len={longTitle60.Length}");

            var (rtCreate, _) = await ExecAsync(new AiAction
            {
                Op = "create_goal", Title = "路标往返",
                Milestones = new List<AiMilestone>
                {
                    new() { Title = "定题" },
                    new() { Title = longTitle60 },
                    new() { Title = "写提纲" }
                },
                NextStepTitle = "先列提纲", NextStepMinutes = 20
            });
            check("P1-A 夹具：create_goal 建 3 站（含 60 字长标题）成功",
                rtCreate.Ok && rtCreate.Id is not null, rtCreate.Detail);
            var rtId = rtCreate.Id!.Value;
            var rt0 = await GoalAsync(rtId);

            var rtLine0 = GoalTools.FormatForModel(rt0, today);
            var rtParsed0 = ParseMilestonesFromLine(rtLine0);
            check("P1-A BuildLine 每站带 [id=…]（未完成也带），格式 = `序号. [id=…] 标题 ○/✓`",
                rtParsed0.Count == 3
                && rtParsed0.Select(x => x.Id).SequenceEqual(rt0.Milestones.Select(m => m.Id))
                && rtLine0.Contains($"1. [id={rt0.Milestones[0].Id}] 定题 ○")
                && rtLine0.Contains($"3. [id={rt0.Milestones[2].Id}] 写提纲 ○"),
                rtLine0);
            check("N-1 BuildLine 路标标题不截断（60 字逐字输出，不是 40 字 + …）",
                rtParsed0.Count == 3 && rtParsed0[1].Title == longTitle60
                && rtLine0.Contains(longTitle60)
                && !rtLine0.Contains(longTitle60[..40] + "…"),
                $"titles={string.Join(" / ", rtParsed0.Select(x => x.Title.Length))}");

            // 先点亮前两站（保留 id），拿到 DoneAt，再走「读 → 回传」round-trip。
            var (rtMark, _) = await ExecAsync(new AiAction
            {
                Op = "set_goal_milestones", Id = rtId,
                Milestones = rt0.Milestones.Select((m, i) => new AiMilestone
                {
                    Id = m.Id, Title = m.Title, Done = i < 2
                }).ToList()
            }, "点亮前两站");
            var rt1 = await GoalAsync(rtId);
            var rtDoneAt0 = rt1.Milestones[0].DoneAt;
            var rtDoneAt1 = rt1.Milestones[1].DoneAt;
            check("P1-A 夹具：点亮前两站后 Done=2 / Walked 仍 0 / DoneAt 有值",
                rtMark.Ok && rt1.DoneMilestoneCount == 2 && rt1.Walked.Count == 0
                && rtDoneAt0 is not null && rtDoneAt1 is not null, rtMark.Detail);

            var rtLine1 = GoalTools.FormatForModel(rt1, today);
            var rtParsed1 = ParseMilestonesFromLine(rtLine1);
            check("P1-A BuildLine 已完成站同样带 id、用 ✓；未完成站带 id、用 ○；长标题仍逐字",
                rtParsed1.Count == 3 && rtParsed1[0].Done && rtParsed1[1].Done && !rtParsed1[2].Done
                && rtLine1.Contains($"[id={rt1.Milestones[0].Id}] 定题 ✓")
                && rtLine1.Contains($"[id={rt1.Milestones[1].Id}] {longTitle60} ✓")
                && rtLine1.Contains($"[id={rt1.Milestones[2].Id}] 写提纲 ○")
                && rtParsed1[1].Title == longTitle60,
                rtLine1);

            // 模拟模型：只从 query 文本里抽 id/title、不传 done（= 沿用原状态）→ set_goal_milestones。
            var (rtBack, rtBackBatch) = await ExecAsync(new AiAction
            {
                Op = "set_goal_milestones", Id = rtId,
                Milestones = rtParsed1.Select(x => new AiMilestone { Id = x.Id, Title = x.Title }).ToList()
            }, "round-trip 回传");
            var rt2 = await GoalAsync(rtId);
            check("P1-A round-trip：BuildLine → 解析 id/title → set_goal_milestones（省略 done）→ id 原样、Done 保留、DoneAt 不变、Walked 不新增",
                rtBack.Ok && rt2.Milestones.Count == 3
                && rt2.Milestones.Select(m => m.Id).SequenceEqual(rt1.Milestones.Select(m => m.Id))
                && rt2.Milestones.Select(m => m.Title).SequenceEqual(new[] { "定题", longTitle60, "写提纲" })
                && rt2.DoneMilestoneCount == 2 && rt2.Walked.Count == 0
                && rt2.Milestones[0].DoneAt == rtDoneAt0 && rt2.Milestones[1].DoneAt == rtDoneAt1
                && !rt2.Milestones[2].Done,
                $"ok={rtBack.Ok} done={rt2.DoneMilestoneCount} walked={rt2.Walked.Count} title2={rt2.Milestones.ElementAtOrDefault(1)?.Title}");
            check("N-1 round-trip 后 60 字长标题逐字相同、无截断省略号",
                rt2.Milestones.Count == 3 && rt2.Milestones[1].Title == longTitle60
                && !rt2.Milestones[1].Title.EndsWith("…", StringComparison.Ordinal),
                rt2.Milestones.ElementAtOrDefault(1)?.Title);
            check("P1-A round-trip 前后完全一样 → 不写空日志（BatchId=null）", rtBackBatch is null, null);

            // 真实 query_goals 路径（QueryForModelAsync）同样带 id、不截断。
            var rtQuery = await tools.QueryForModelAsync(new AiAction { Op = "query_goals", Id = rtId }, today);
            check("P1-A query_goals 详情文本同样每站带 id、长标题不截断",
                rtQuery.Contains($"[id={rt1.Milestones[0].Id}] 定题 ✓")
                && rtQuery.Contains($"[id={rt1.Milestones[1].Id}] {longTitle60} ✓")
                && rtQuery.Contains($"[id={rt1.Milestones[2].Id}] 写提纲 ○"),
                rtQuery);

            // 未知 / 重复路标 id：用户可读 + 原 id 只在 ModelDetail。
            var ghostMilestoneId = Guid.NewGuid();
            var (rtUnknown, _) = await ExecAsync(new AiAction
            {
                Op = "set_goal_milestones", Id = rtId,
                Milestones = new List<AiMilestone> { new() { Id = ghostMilestoneId, Title = "编出来的路标" } }
            }, "未知路标 id");
            var rtAfterUnknown = await GoalAsync(rtId);
            check("P1-A 未知路标 id → Fail（用户 Detail 无字母 / 无 id；ModelDetail 保留 query_goals 原文与原 id）；目标未变",
                !rtUnknown.Ok
                && !Regex.IsMatch(rtUnknown.Detail, "[A-Za-z]")
                && !rtUnknown.Detail.Contains(ghostMilestoneId.ToString())
                && (rtUnknown.ModelDetail ?? "").Contains("不属于这个目标")
                && (rtUnknown.ModelDetail ?? "").Contains("query_goals")
                && (rtUnknown.ModelDetail ?? "").Contains(ghostMilestoneId.ToString())
                && rtAfterUnknown.Milestones.Count == 3 && rtAfterUnknown.DoneMilestoneCount == 2
                && rtAfterUnknown.Walked.Count == 0,
                $"detail=「{rtUnknown.Detail}」 model=「{rtUnknown.ModelDetail}」");

            var rtDuplicateId = rt1.Milestones[0].Id;
            var (rtDup, _) = await ExecAsync(new AiAction
            {
                Op = "set_goal_milestones", Id = rtId,
                Milestones = new List<AiMilestone>
                {
                    new() { Id = rtDuplicateId, Title = "定题" },
                    new() { Id = rtDuplicateId, Title = "定题重复" }
                }
            }, "重复路标 id");
            check("P1-A 路标 id 重复 → Fail（用户 Detail 无字母 / 无 id；ModelDetail 保留重复 id 原文）；目标未变",
                !rtDup.Ok && !Regex.IsMatch(rtDup.Detail, "[A-Za-z]")
                && !rtDup.Detail.Contains(rtDuplicateId.ToString())
                && (rtDup.ModelDetail ?? "").Contains("路标 id 重复了")
                && (rtDup.ModelDetail ?? "").Contains(rtDuplicateId.ToString())
                && (await GoalAsync(rtId)).Milestones.Count == 3,
                $"detail=「{rtDup.Detail}」 model=「{rtDup.ModelDetail}」");

            // ============================================================
            // 二、P1-F：所有失败分支 Detail 用户可读、ModelDetail 保留原文
            // ============================================================
            void CheckFail(string name, ActionOutcome o, string expectedModel)
            {
                var detail = o.Detail ?? string.Empty;
                var model = o.ModelDetail ?? o.Detail ?? string.Empty;
                var hasAscii = Regex.IsMatch(detail, "[A-Za-z]");
                var hasGuid = Regex.IsMatch(detail,
                    "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
                var ok = !o.Ok && detail.Length > 0 && !hasAscii && !hasGuid
                         && !string.IsNullOrWhiteSpace(o.ModelDetail)
                         && model.Contains(expectedModel, StringComparison.Ordinal);
                check($"P1-F {name}：Detail 用户可读（无字母 / 工具名 / 参数 / id / Guid）；ModelDetail 保留原文", ok,
                    ok ? null : $"ok={o.Ok} detail=「{detail}」 model=「{model}」 expect=「{expectedModel}」");
            }

            // 夹具：一个没有截止日的进行中目标（有 2 站路标 + 下一段）、一个没有下一段的目标、一个先放下的目标。
            var (failCreate, _) = await ExecAsync(new AiAction
            {
                Op = "create_goal", Title = "失败文案夹具",
                Milestones = new List<AiMilestone> { new() { Title = "一站" }, new() { Title = "二站" } },
                NextStepTitle = "做一点", NextStepNotes = "说明", NextStepMinutes = 20
            }, "失败文案夹具");
            var failGoalId = failCreate.Id!.Value;
            var failGoal0 = await GoalAsync(failGoalId);
            var failM1 = failGoal0.Milestones[0].Id;

            var (noNextCreate, _) = await ExecAsync(new AiAction { Op = "create_goal", Title = "没有下一段夹具" }, "没有下一段夹具");
            var noNextGoalId = noNextCreate.Id!.Value;

            var (pausedCreate, _) = await ExecAsync(new AiAction
            {
                Op = "create_goal", Title = "先放下夹具", NextStepTitle = "放下的一段"
            }, "先放下夹具");
            var pausedGoalId = pausedCreate.Id!.Value;
            await ExecAsync(new AiAction { Op = "update_goal", Id = pausedGoalId, Status = "paused" }, "先放下夹具");

            var ghostGoalId = Guid.NewGuid();
            var dayAStr = dayA.ToString("yyyy-MM-dd");

            var failCases = new (string Name, Func<AiAction> Make, string ExpectedModel)[]
            {
                // query_goals 当写执行 / 未知 op
                ("query_goals 当写执行", () => new AiAction { Op = "query_goals" }, "query_goals 是只读查询"),
                ("未知 op", () => new AiAction { Op = "archive_everything" }, "写工具只有：create_goal"),
                ("空 op", () => new AiAction { Op = "" }, "写工具只有：create_goal"),

                // create_goal
                ("create_goal 空标题", () => new AiAction { Op = "create_goal", Title = "   " }, "没给目标名称（title）"),
                ("create_goal 名称超长", () => new AiAction { Op = "create_goal", Title = new string('名', 201) }, "最多 200 字（title）"),
                ("create_goal 为什么超长", () => new AiAction { Op = "create_goal", Title = "x", Why = new string('因', 2001) }, "最多 2000 字（why）"),
                ("create_goal 截止日格式", () => new AiAction { Op = "create_goal", Title = "x", DueDate = "12/25" }, "yyyy-MM-dd（dueDate）"),
                ("create_goal 截止时刻格式", () => new AiAction { Op = "create_goal", Title = "x", DueDate = dayAStr, DueTime = "25:99" }, "HH:mm（dueTime）"),
                ("create_goal 只给时刻没给日期", () => new AiAction { Op = "create_goal", Title = "x", DueTime = "09:00" }, "给了 dueTime 就要同时给 dueDate"),
                ("create_goal 路标过多", () => new AiAction
                {
                    Op = "create_goal", Title = "x",
                    Milestones = Enumerable.Range(0, 9).Select(i => new AiMilestone { Title = $"站{i}" }).ToList()
                }, "路标最多 8 个"),
                ("create_goal 路标空标题", () => new AiAction
                {
                    Op = "create_goal", Title = "x", Milestones = new List<AiMilestone> { new() { Title = " " } }
                }, "没给 title"),
                ("create_goal 路标标题超长", () => new AiAction
                {
                    Op = "create_goal", Title = "x", Milestones = new List<AiMilestone> { new() { Title = new string('路', 101) } }
                }, "最多 100 字（milestones[0].title）"),
                ("create_goal 下一段空标题", () => new AiAction { Op = "create_goal", Title = "x", NextStepTitle = "  " }, "nextStepTitle 但是空的"),
                ("create_goal 下一段标题超长", () => new AiAction { Op = "create_goal", Title = "x", NextStepTitle = new string('段', 201) }, "最多 200 字（nextStepTitle）"),
                ("create_goal 下一段说明超长", () => new AiAction { Op = "create_goal", Title = "x", NextStepTitle = "y", NextStepNotes = new string('说', 2001) }, "下一段说明太长了"),
                ("create_goal 下一段估时越界", () => new AiAction { Op = "create_goal", Title = "x", NextStepTitle = "y", NextStepMinutes = 999 }, "nextStepMinutes 要在 1–600 之间"),
                ("create_goal 有说明没标题", () => new AiAction { Op = "create_goal", Title = "x", NextStepNotes = "说明" }, "却没给 nextStepTitle"),

                // update_goal
                ("update_goal 缺 id", () => new AiAction { Op = "update_goal", Title = "新名" }, "没给要改哪个目标（id）"),
                ("update_goal 找不到", () => new AiAction { Op = "update_goal", Id = ghostGoalId, Title = "新名" }, $"找不到这个目标（{ghostGoalId}）"),
                ("update_goal 空名字", () => new AiAction { Op = "update_goal", Id = failGoalId, Title = "   " }, "目标名称不能改成空的"),
                ("update_goal 名字超长", () => new AiAction { Op = "update_goal", Id = failGoalId, Title = new string('名', 201) }, "最多 200 字（title）"),
                ("update_goal 为什么超长", () => new AiAction { Op = "update_goal", Id = failGoalId, Why = new string('因', 2001) }, "最多 2000 字（why）"),
                ("update_goal 截止日格式", () => new AiAction { Op = "update_goal", Id = failGoalId, DueDate = "12/25" }, "清空用 \"\" 或 \"none\"；dueDate"),
                ("update_goal 截止时刻格式", () => new AiAction { Op = "update_goal", Id = failGoalId, DueTime = "25:99" }, "HH:mm（dueTime）"),
                ("update_goal 清空截止还给时刻", () => new AiAction { Op = "update_goal", Id = failGoalId, DueDate = "", DueTime = "09:00" }, "dueDate 要清空时不能再给 dueTime"),
                ("update_goal 只给时刻但目标没截止日", () => new AiAction { Op = "update_goal", Id = failGoalId, DueTime = "09:00" }, "只给 dueTime 不知道该改哪一天，请同时给 dueDate"),
                ("update_goal 未知状态", () => new AiAction { Op = "update_goal", Id = failGoalId, Status = "frozen" }, "只能用：active（进行中）"),
                ("update_goal 什么都没给", () => new AiAction { Op = "update_goal", Id = failGoalId }, "至少要给 title / why / dueDate / dueTime / status"),

                // set_goal_milestones
                ("set_goal_milestones 缺 id", () => new AiAction { Op = "set_goal_milestones", Milestones = new List<AiMilestone> { new() { Title = "a" } } }, "没给要改哪个目标（id）"),
                ("set_goal_milestones 找不到", () => new AiAction { Op = "set_goal_milestones", Id = ghostGoalId, Milestones = new List<AiMilestone> { new() { Title = "a" } } }, $"找不到这个目标（{ghostGoalId}）"),
                ("set_goal_milestones 没给列表", () => new AiAction { Op = "set_goal_milestones", Id = failGoalId }, "没给 milestones"),
                ("set_goal_milestones 路标过多", () => new AiAction
                {
                    Op = "set_goal_milestones", Id = failGoalId,
                    Milestones = Enumerable.Range(0, 9).Select(i => new AiMilestone { Title = $"站{i}" }).ToList()
                }, "路标最多 8 个"),
                ("set_goal_milestones 路标空标题", () => new AiAction
                {
                    Op = "set_goal_milestones", Id = failGoalId, Milestones = new List<AiMilestone> { new() { Title = " " } }
                }, "没给 title"),
                ("set_goal_milestones 路标标题超长", () => new AiAction
                {
                    Op = "set_goal_milestones", Id = failGoalId, Milestones = new List<AiMilestone> { new() { Title = new string('路', 101) } }
                }, "最多 100 字（milestones[0].title）"),
                ("set_goal_milestones 未知路标 id", () => new AiAction
                {
                    Op = "set_goal_milestones", Id = failGoalId,
                    Milestones = new List<AiMilestone> { new() { Id = Guid.NewGuid(), Title = "编的" } }
                }, "不属于这个目标"),
                ("set_goal_milestones 重复路标 id", () => new AiAction
                {
                    Op = "set_goal_milestones", Id = failGoalId,
                    Milestones = new List<AiMilestone>
                    {
                        new() { Id = failM1, Title = "一站" },
                        new() { Id = failM1, Title = "一站重复" }
                    }
                }, "路标 id 重复了"),

                // set_goal_next_step
                ("set_goal_next_step 缺 id", () => new AiAction { Op = "set_goal_next_step", NextStepTitle = "a" }, "没给要改哪个目标（id）"),
                ("set_goal_next_step 找不到", () => new AiAction { Op = "set_goal_next_step", Id = ghostGoalId, NextStepTitle = "a" }, $"找不到这个目标（{ghostGoalId}）"),
                ("set_goal_next_step 没给标题", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId }, "没给 nextStepTitle"),
                ("set_goal_next_step 空标题", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId, NextStepTitle = "  " }, "nextStepTitle 是空的"),
                ("set_goal_next_step 标题超长", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId, NextStepTitle = new string('段', 201) }, "最多 200 字（nextStepTitle）"),
                ("set_goal_next_step 说明超长", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId, NextStepTitle = "新的一段", NextStepNotes = new string('说', 2001) }, "下一段说明太长了"),
                ("set_goal_next_step 估时超上限", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId, NextStepTitle = "新的一段", NextStepMinutes = 601 }, "nextStepMinutes 要在 1–600 之间"),
                ("set_goal_next_step 估时负数", () => new AiAction { Op = "set_goal_next_step", Id = failGoalId, NextStepTitle = "新的一段", NextStepMinutes = -1 }, "nextStepMinutes 要在 1–600 之间"),

                // schedule_next_step
                ("schedule_next_step 缺 id", () => new AiAction { Op = "schedule_next_step", Date = dayAStr, Time = "09:00" }, "没给要排哪个目标（id）"),
                ("schedule_next_step 找不到", () => new AiAction { Op = "schedule_next_step", Id = ghostGoalId, Date = dayAStr, Time = "09:00" }, $"找不到这个目标（{ghostGoalId}）"),
                ("schedule_next_step 没有下一段", () => new AiAction { Op = "schedule_next_step", Id = noNextGoalId, Date = dayAStr, Time = "09:00" }, "先用 set_goal_next_step 定一段，再排进日程"),
                ("schedule_next_step 目标不是进行中", () => new AiAction { Op = "schedule_next_step", Id = pausedGoalId, Date = dayAStr, Time = "09:00" }, "先 update_goal 把 status 改回 active"),
                ("schedule_next_step 缺日期", () => new AiAction { Op = "schedule_next_step", Id = failGoalId, Time = "09:00" }, "没给 date（排到哪一天，yyyy-MM-dd）"),
                ("schedule_next_step 日期格式", () => new AiAction { Op = "schedule_next_step", Id = failGoalId, Date = "明天", Time = "09:00" }, "yyyy-MM-dd（date）"),
                ("schedule_next_step 时间格式", () => new AiAction { Op = "schedule_next_step", Id = failGoalId, Date = dayAStr, Time = "25:99" }, "HH:mm（time）"),

                // complete_next_step
                ("complete_next_step 缺 id", () => new AiAction { Op = "complete_next_step" }, "没给哪个目标做完了（id）"),
                ("complete_next_step 找不到", () => new AiAction { Op = "complete_next_step", Id = ghostGoalId }, $"找不到这个目标（{ghostGoalId}）"),
                ("complete_next_step 没有下一段", () => new AiAction { Op = "complete_next_step", Id = noNextGoalId }, "还没有下一段（nextStep 为空）"),

                // delete_goal
                ("delete_goal 缺 id", () => new AiAction { Op = "delete_goal" }, "没给要删哪个目标（id）"),
                ("delete_goal 找不到", () => new AiAction { Op = "delete_goal", Id = ghostGoalId, Confirmed = true }, $"找不到这个目标（{ghostGoalId}）"),
                ("delete_goal 未确认", () => new AiAction { Op = "delete_goal", Id = failGoalId }, "必须先问过用户"),
            };

            foreach (var fc in failCases)
            {
                var o = await ExecAsync(fc.Make());
                CheckFail(fc.Name, o.O, fc.ExpectedModel);
            }

            var failGoalAfter = await GoalAsync(failGoalId);
            check("P1-F 所有失败分支（含未知 op / 当写执行的 query_goals）都在上面逐条验过，且失败没动库（夹具目标原样）",
                failCases.Length >= 55
                && failGoalAfter.Name == "失败文案夹具" && failGoalAfter.Milestones.Count == 2
                && failGoalAfter.NextStep?.Title == "做一点" && failGoalAfter.NextStep?.Notes == "说明"
                && failGoalAfter.NextStep?.EstimateMinutes == 20 && failGoalAfter.NextStepItemId is null,
                $"cases={failCases.Length} name={failGoalAfter.Name} next={failGoalAfter.NextStep?.Title}");

            // 静态兜底：GoalTools.cs 里每个 Fail(...) 调用都必须恰好 3 个参数（用户短句 + 模型原文），不能漏 ModelDetail。
            var goalToolsSrc = ReadSrc(Path.Combine("DayManager.Api", "Modules", "Goals", "GoalTools.cs"));
            var failScan = ScanFailCalls(goalToolsSrc);
            check("P1-F 源码兜底：GoalTools.cs 每个 Fail(...) 调用都是 3 参（op, 用户短句, 模型原文），没有 2 参 / null 原文",
                goalToolsSrc.Length > 0 && failScan.Calls >= 60 && failScan.Bad.Count == 0,
                $"calls={failScan.Calls} bad={failScan.Bad.Count}" +
                (failScan.Bad.Count > 0 ? " :: " + string.Join(" || ", failScan.Bad.Take(3)) : ""));

            // ============================================================
            // 三、P2-5a：set_goal_next_step 省略 notes/minutes 沿用旧值；显式 ""/0 清
            // ============================================================
            var (stepCreate, _) = await ExecAsync(new AiAction
            {
                Op = "create_goal", Title = "下一段沿用夹具",
                NextStepTitle = "写提纲初稿", NextStepNotes = "只写三级标题，不写正文", NextStepMinutes = 25
            });
            var stepId = stepCreate.Id!.Value;

            async Task<(ActionOutcome O, GoalNextStep? Next)> SetNextAsync(
                string title, string? notes, int? minutes, bool notesGiven = true, bool minutesGiven = true)
            {
                var a = new AiAction { Op = "set_goal_next_step", Id = stepId, NextStepTitle = title };
                if (notesGiven)
                {
                    a.NextStepNotes = notes;
                }

                if (minutesGiven)
                {
                    a.NextStepMinutes = minutes;
                }

                var o = await ExecAsync(a);
                var g = await GoalAsync(stepId);
                return (o.O, g.NextStep);
            }

            var stepA = await SetNextAsync("写提纲初稿（换标题）", null, null, notesGiven: false, minutesGiven: false);
            check("P2-5a 只传 nextStepTitle（省略 notes/minutes）→ 沿用旧 Notes / EstimateMinutes",
                stepA.O.Ok && stepA.Next?.Title == "写提纲初稿（换标题）"
                && stepA.Next?.Notes == "只写三级标题，不写正文" && stepA.Next?.EstimateMinutes == 25,
                $"ok={stepA.O.Ok} notes={stepA.Next?.Notes} min={stepA.Next?.EstimateMinutes} detail={stepA.O.Detail}");

            var stepB = await SetNextAsync("写提纲初稿（清说明）", "", null, notesGiven: true, minutesGiven: false);
            check("P2-5a 显式 NextStepNotes=\"\" → 清说明；省略 minutes → 沿用旧 25",
                stepB.O.Ok && stepB.Next?.Notes is null && stepB.Next?.EstimateMinutes == 25,
                $"notes={stepB.Next?.Notes ?? "(null)"} min={stepB.Next?.EstimateMinutes} detail={stepB.O.Detail}");

            var stepC = await SetNextAsync("写提纲初稿（新值）", "先列五个要点", 15);
            check("P2-5a 给新值 → Notes / EstimateMinutes 都用新值",
                stepC.O.Ok && stepC.Next?.Notes == "先列五个要点" && stepC.Next?.EstimateMinutes == 15,
                $"notes={stepC.Next?.Notes} min={stepC.Next?.EstimateMinutes} detail={stepC.O.Detail}");

            var stepD = await SetNextAsync("写提纲初稿（再换标题）", null, null, notesGiven: false, minutesGiven: false);
            check("P2-5a 再次只传标题 → 沿用上一轮的新值（Notes=先列五个要点 / 15 分钟）",
                stepD.O.Ok && stepD.Next?.Notes == "先列五个要点" && stepD.Next?.EstimateMinutes == 15,
                $"notes={stepD.Next?.Notes} min={stepD.Next?.EstimateMinutes}");

            var stepE = await SetNextAsync("写提纲初稿（清估时）", null, 0, notesGiven: false, minutesGiven: true);
            check("P2-5a 显式 NextStepMinutes=0 → 清估时（不报错）；省略 notes → 沿用旧说明",
                stepE.O.Ok && stepE.Next?.EstimateMinutes is null && stepE.Next?.Notes == "先列五个要点",
                $"ok={stepE.O.Ok} notes={stepE.Next?.Notes} min={stepE.Next?.EstimateMinutes} detail={stepE.O.Detail}");

            var stepF = await SetNextAsync("写提纲初稿（空白说明）", "   ", null, notesGiven: true, minutesGiven: false);
            check("P2-5a 显式 NextStepNotes 全空白 → 清说明（等同 \"\"）；省略 minutes → 沿用旧 null",
                stepF.O.Ok && stepF.Next?.Notes is null && stepF.Next?.EstimateMinutes is null,
                $"notes={stepF.Next?.Notes ?? "(null)"} min={stepF.Next?.EstimateMinutes}");

            var stepG = await SetNextAsync("写提纲初稿（再给值）", "最终说明", 30);
            check("P2-5a 清空后再给新值 → 正常写回",
                stepG.O.Ok && stepG.Next?.Notes == "最终说明" && stepG.Next?.EstimateMinutes == 30,
                $"notes={stepG.Next?.Notes} min={stepG.Next?.EstimateMinutes}");

            var stepH = await SetNextAsync("写提纲初稿（全清）", "", 0);
            check("P2-5a 显式 \"\" + 0 同时清 → Notes / EstimateMinutes 都为 null",
                stepH.O.Ok && stepH.Next?.Notes is null && stepH.Next?.EstimateMinutes is null,
                $"notes={stepH.Next?.Notes ?? "(null)"} min={stepH.Next?.EstimateMinutes}");

            // 没下一段的目标：省略 notes/minutes → 沿用即 null。
            var (noNext2Create, _) = await ExecAsync(new AiAction { Op = "create_goal", Title = "原本没下一段" });
            var noNext2Id = noNext2Create.Id!.Value;
            var (noNext2Set, _) = await ExecAsync(new AiAction
            {
                Op = "set_goal_next_step", Id = noNext2Id, NextStepTitle = "第一段"
            });
            var noNext2Goal = await GoalAsync(noNext2Id);
            check("P2-5a before.NextStep 为 null（本来没下一段）+ 只传标题 → Notes / EstimateMinutes 为 null",
                noNext2Set.Ok && noNext2Goal.NextStep?.Title == "第一段"
                && noNext2Goal.NextStep?.Notes is null && noNext2Goal.NextStep?.EstimateMinutes is null,
                $"ok={noNext2Set.Ok} notes={noNext2Goal.NextStep?.Notes ?? "(null)"} min={noNext2Goal.NextStep?.EstimateMinutes}");

            // 非法值仍拒绝、且不动旧值。
            var stepBadNotes = await SetNextAsync("不该生效的标题", new string('说', 2001), null, notesGiven: true, minutesGiven: false);
            var afterBadNotes = await GoalAsync(stepId);
            check("P2-5a 说明超长仍 Fail（用户可读 / 无字母），旧下一段原样不动",
                !stepBadNotes.O.Ok && !Regex.IsMatch(stepBadNotes.O.Detail, "[A-Za-z]")
                && (stepBadNotes.O.ModelDetail ?? "").Contains("下一段说明太长了")
                && afterBadNotes.NextStep?.Title == "写提纲初稿（全清）" && afterBadNotes.NextStep?.Notes is null,
                $"detail=「{stepBadNotes.O.Detail}」 title={afterBadNotes.NextStep?.Title}");
            var stepBadMinutes = await SetNextAsync("不该生效的标题", null, 601, notesGiven: false, minutesGiven: true);
            var afterBadMinutes = await GoalAsync(stepId);
            check("P2-5a 估时 601 仍 Fail（用户可读 / 无字母），旧下一段原样不动",
                !stepBadMinutes.O.Ok && !Regex.IsMatch(stepBadMinutes.O.Detail, "[A-Za-z]")
                && (stepBadMinutes.O.ModelDetail ?? "").Contains("nextStepMinutes 要在 1–600 之间")
                && afterBadMinutes.NextStep?.Title == "写提纲初稿（全清）",
                $"detail=「{stepBadMinutes.O.Detail}」 title={afterBadMinutes.NextStep?.Title}");

            // ============================================================
            // 四、P2-1：取消勾回滚目标推进（真仓储）
            // ============================================================
            var (rollGoalId, rollItemId) = await NewScheduledAsync("回滚目标", "看第一章第一节", "先看目录和标题", 30);
            var rollBefore = await GoalAsync(rollGoalId);
            var rollItemBefore = await ItemAsync(rollItemId);
            check("P2-1 夹具：下一段已排进日程并挂上（NextStepItemId == 日程 id、日程 Pending、挂 ProjectId）",
                rollBefore.NextStepItemId == rollItemId && rollItemBefore is not null
                && rollItemBefore.ProjectId == rollGoalId && rollItemBefore.Status == ItemStatus.Pending
                && rollBefore.NextStep?.Title == "看第一章第一节" && rollBefore.Walked.Count == 0,
                $"link={rollBefore.NextStepItemId} item={rollItemBefore?.Status}");

            // ---- 勾完成（界面路径：ToggleDoneAsync → OnItemCompletedAsync） ----
            var rolledDone = await repo.ToggleDoneAsync(rollItemId);
            var advanced = await goalRepo.OnItemCompletedAsync(rollItemId);
            var rollAdv = await GoalAsync(rollGoalId);
            var rollAdvItem = await ItemAsync(rollItemId);
            var advStep = rollAdv.Walked.Count > 0 ? rollAdv.Walked[^1] : null;
            check("P2-1 勾完成 → OnItemCompletedAsync 返回 1 组；walked +1、SourceItemId=日程、带下一段快照；NextStep / NextStepItemId 清空",
                rolledDone?.Status == ItemStatus.Done && advanced.Count == 1
                && advanced[0].Before.NextStep?.Title == "看第一章第一节" && advanced[0].Before.NextStepItemId == rollItemId
                && rollAdv.NextStep is null && rollAdv.NextStepItemId is null && rollAdvItem?.Status == ItemStatus.Done
                && rollAdv.Walked.Count == rollBefore.Walked.Count + 1
                && advStep is not null && advStep.Title == "看第一章第一节" && advStep.Kind == GoalWalkedStep.StepKind
                && advStep.SourceItemId == rollItemId && advStep.DoneAt is not null
                && advStep.RestoreNextStep is not null
                && advStep.RestoreNextStep.Title == "看第一章第一节"
                && advStep.RestoreNextStep.Notes == "先看目录和标题"
                && advStep.RestoreNextStep.EstimateMinutes == 30,
                $"count={advanced.Count} walked={rollAdv.Walked.Count} src={advStep?.SourceItemId} next={rollAdv.NextStep?.Title}");

            var rawWalked = await RawWalkedJsonAsync(rollGoalId);
            check("P2-1 walked 的 SourceItemId / RestoreNextStep 落进 JSON（camelCase，不用迁移；旧数据缺字段读成 null）",
                rawWalked is not null && rawWalked.Contains("\"sourceItemId\"") && rawWalked.Contains("\"restoreNextStep\"")
                && rawWalked.Contains($"\"sourceItemId\":\"{rollItemId}\"")
                && rawWalked.Contains("\"notes\":") && rawWalked.Contains("\"estimateMinutes\":30"),
                rawWalked);

            // 旧库里的 walked JSON 没有新字段：读成 null，重新序列化不凭空多写字段（不迁移；GoalSnapshot 仍稳定）。
            const string legacyWalkedJson =
                "[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"title\":\"旧的一段\",\"kind\":\"step\",\"doneAt\":\"2026-12-18T10:00:00+08:00\"}]";
            var legacyWalked = GoalJson.ParseWalked(legacyWalkedJson);
            var legacyWalkedBack = GoalJson.SerializeWalked(legacyWalked);
            var legacyWalkedAgain = GoalJson.ParseWalked(legacyWalkedBack);
            check("P2-1 旧 walked JSON（无 sourceItemId / restoreNextStep）读成 null；重新序列化不带新字段（不迁移、快照稳定）",
                legacyWalked.Count == 1 && legacyWalked[0].SourceItemId is null && legacyWalked[0].RestoreNextStep is null
                && legacyWalkedBack is not null
                && !legacyWalkedBack.Contains("\"sourceItemId\"") && !legacyWalkedBack.Contains("\"restoreNextStep\"")
                && legacyWalkedAgain.Count == 1 && legacyWalkedAgain[0].Title == "旧的一段"
                && legacyWalkedAgain[0].Kind == GoalWalkedStep.StepKind,
                legacyWalkedBack);

            var autoAgain = await tools.LogNextStepAutoCompletedAsync(rollItemId, null, default, null);
            check("P2-1 已推进过再调 OnItemCompletedAsync / LogNextStepAutoCompletedAsync：命中 0、不写空日志（返回传入 batchId=null）",
                (await goalRepo.OnItemCompletedAsync(rollItemId)).Count == 0 && autoAgain is null, null);

            // ---- 取消勾（界面路径：ToggleDoneAsync → OnItemUncompletedAsync） ----
            var unDone = await repo.ToggleDoneAsync(rollItemId);
            var rolled = await goalRepo.OnItemUncompletedAsync(rollItemId);
            var rollBack = await GoalAsync(rollGoalId);
            var rollBackItem = await ItemAsync(rollItemId);
            check("P2-1 取消勾 → OnItemUncompletedAsync 返回 1 组；walked 回原样、NextStep 恢复（title/notes/minutes）、NextStepItemId 挂回原日程",
                unDone?.Status == ItemStatus.Pending && rolled.Count == 1
                && rolled[0].Before.NextStep is null && rolled[0].After.NextStep?.Title == "看第一章第一节"
                && rollBackItem?.Status == ItemStatus.Pending
                && rollBack.Walked.Count == rollBefore.Walked.Count
                && rollBack.NextStep is not null && rollBack.NextStep.Title == "看第一章第一节"
                && rollBack.NextStep.Notes == "先看目录和标题" && rollBack.NextStep.EstimateMinutes == 30
                && rollBack.NextStepItemId == rollItemId
                && rollBack.DoneMilestoneCount == rollBefore.DoneMilestoneCount,
                $"count={rolled.Count} next={rollBack.NextStep?.Title} notes={rollBack.NextStep?.Notes} min={rollBack.NextStep?.EstimateMinutes} link={rollBack.NextStepItemId} walked={rollBack.Walked.Count}");

            // 回滚后再次勾完成 → 再次推进；再取消 → 再回滚（可反复）。
            await repo.ToggleDoneAsync(rollItemId);
            var advanced2 = await goalRepo.OnItemCompletedAsync(rollItemId);
            var rollAdv2 = await GoalAsync(rollGoalId);
            check("P2-1 回滚后再次勾完成可再次推进（walked +1、SourceItemId=日程、NextStep 清）",
                advanced2.Count == 1 && rollAdv2.Walked.Count == 1
                && rollAdv2.Walked[^1].SourceItemId == rollItemId
                && rollAdv2.NextStep is null && rollAdv2.NextStepItemId is null,
                $"count={advanced2.Count} walked={rollAdv2.Walked.Count}");

            await repo.ToggleDoneAsync(rollItemId);
            var rolled2 = await goalRepo.OnItemUncompletedAsync(rollItemId);
            var rollBack2 = await GoalAsync(rollGoalId);
            check("P2-1 第二次取消 → 再次回滚（walked 0、NextStep 恢复、链接挂回）",
                rolled2.Count == 1 && rollBack2.Walked.Count == 0
                && rollBack2.NextStep?.Title == "看第一章第一节"
                && rollBack2.NextStep?.Notes == "先看目录和标题" && rollBack2.NextStep?.EstimateMinutes == 30
                && rollBack2.NextStepItemId == rollItemId,
                $"count={rolled2.Count} walked={rollBack2.Walked.Count} next={rollBack2.NextStep?.Title} link={rollBack2.NextStepItemId}");

            check("P2-1 OnItemUncompletedAsync 不命中（已回滚 / 随机 id）→ 空列表、不改目标",
                (await goalRepo.OnItemUncompletedAsync(rollItemId)).Count == 0
                && (await goalRepo.OnItemUncompletedAsync(Guid.NewGuid())).Count == 0
                && (await GoalAsync(rollGoalId)).Walked.Count == 0
                && (await GoalAsync(rollGoalId)).NextStepItemId == rollItemId, null);

            // ---- 手动「做完了」写入的 walked 不带 SourceItemId → 取消勾不误回滚 ----
            var (manualGoalId, manualItemId) = await NewScheduledAsync("手动完成目标", "手动完成的一段", "手动说明", 20);
            var manualDone = await goalRepo.CompleteNextStepAsync(manualGoalId);
            var manualItemAfter = await ItemAsync(manualItemId);
            var manualGoalAfter = await GoalAsync(manualGoalId);
            check("P2-1 手动「做完了」（CompleteNextStepAsync）：walked 无 SourceItemId / 无快照、NextStep 清、挂着日程被勾完成",
                manualDone is not null && manualGoalAfter.NextStep is null && manualGoalAfter.NextStepItemId is null
                && manualGoalAfter.Walked.Count == 1 && manualGoalAfter.Walked[^1].Title == "手动完成的一段"
                && manualGoalAfter.Walked[^1].SourceItemId is null && manualGoalAfter.Walked[^1].RestoreNextStep is null
                && manualItemAfter?.Status == ItemStatus.Done,
                $"walked={manualGoalAfter.Walked.Count} src={manualGoalAfter.Walked.FirstOrDefault()?.SourceItemId} item={manualItemAfter?.Status}");

            await repo.ToggleDoneAsync(manualItemId); // 取消勾
            var manualUncomplete = await goalRepo.OnItemUncompletedAsync(manualItemId);
            var manualGoalStill = await GoalAsync(manualGoalId);
            check("P2-1 手动「做完了」后取消勾：不误回滚（返回空、walked 仍在、NextStep 仍空）",
                manualUncomplete.Count == 0 && manualGoalStill.Walked.Count == 1
                && manualGoalStill.Walked[0].SourceItemId is null && manualGoalStill.NextStep is null
                && manualGoalStill.NextStepItemId is null,
                $"count={manualUncomplete.Count} walked={manualGoalStill.Walked.Count} next={manualGoalStill.NextStep?.Title}");

            // ---- AI complete_next_step + undo 不回归 ----
            var (aiDoneGoalId, aiDoneItemId) = await NewScheduledAsync("AI 做完了目标", "AI 完成的一段", "AI 说明", 25);
            var (aiDoneOut, aiDoneBatch) = await ExecAsync(new AiAction { Op = "complete_next_step", Id = aiDoneGoalId }, "AI 做完了");
            var aiDoneGoal = await GoalAsync(aiDoneGoalId);
            var aiDoneItem = await ItemAsync(aiDoneItemId);
            var aiDoneStep = aiDoneGoal.Walked.Count > 0 ? aiDoneGoal.Walked[^1] : null;
            check("P2-1 不回归：AI complete_next_step 成功 → 手动样式 walked（SourceItemId=null）、NextStep 清、日程 Done、有批次",
                aiDoneOut.Ok && aiDoneBatch is not null && aiDoneGoal.NextStep is null && aiDoneGoal.NextStepItemId is null
                && aiDoneStep is not null && aiDoneStep.Title == "AI 完成的一段" && aiDoneStep.SourceItemId is null
                && aiDoneItem?.Status == ItemStatus.Done,
                $"ok={aiDoneOut.Ok} batch={aiDoneBatch} src={aiDoneStep?.SourceItemId} item={aiDoneItem?.Status}");

            var aiDoneUndo = aiDoneBatch is null ? null : await logs.UndoBatchAsync(aiDoneBatch.Value, force: false);
            var aiDoneGoalBack = await GoalAsync(aiDoneGoalId);
            var aiDoneItemBack = await ItemAsync(aiDoneItemId);
            check("P2-1 不回归：undo 撤 complete_next_step 批次 → 目标回到原下一段、walked 无该 step、日程回 Pending；取消勾也不误回滚",
                aiDoneUndo is { Success: true } && aiDoneGoalBack.NextStep?.Title == "AI 完成的一段"
                && aiDoneGoalBack.NextStep?.Notes == "AI 说明" && aiDoneGoalBack.NextStep?.EstimateMinutes == 25
                && aiDoneGoalBack.NextStepItemId == aiDoneItemId && aiDoneGoalBack.Walked.Count == 0
                && aiDoneItemBack?.Status == ItemStatus.Pending
                && (await goalRepo.OnItemUncompletedAsync(aiDoneItemId)).Count == 0,
                $"undo={aiDoneUndo?.Success} conflicts={string.Join(";", aiDoneUndo?.Conflicts ?? new List<string>())} next={aiDoneGoalBack.NextStep?.Title} walked={aiDoneGoalBack.Walked.Count} item={aiDoneItemBack?.Status}");

            // ---- LogNextStepAutoCompletedAsync（AI 自动推进写日志）与 undo：快照带 SourceItemId / RestoreNextStep 仍能撤 ----
            var (logGoalId, logItemId) = await NewScheduledAsync("AI 自动推进目标", "AI 自动推进的一段", "自动说明", 35);
            await repo.ToggleDoneAsync(logItemId); // 模拟 ItemTools 已把日程改成 Done
            var logBatch = await tools.LogNextStepAutoCompletedAsync(logItemId, "完成日程，自动记入已走过");
            var logGoalAfter = await GoalAsync(logGoalId);
            var logStep = logGoalAfter.Walked.Count > 0 ? logGoalAfter.Walked[^1] : null;
            var logBatches = logBatch is null ? new List<ActionLogRepository.UndoBatch>() : await logs.GetUndoableBatchesAsync(100);
            var logBatchInfo = logBatches.FirstOrDefault(x => x.BatchId == logBatch);
            check("P2-1 LogNextStepAutoCompletedAsync：自动推进 + 写 1 条目标日志（同批次），walked 带 SourceItemId + 快照",
                logBatch is not null && logBatchInfo is not null && logBatchInfo.EntryCount == 1
                && logGoalAfter.NextStep is null && logGoalAfter.NextStepItemId is null
                && logStep is not null && logStep.SourceItemId == logItemId
                && logStep.RestoreNextStep?.Notes == "自动说明" && logStep.RestoreNextStep?.EstimateMinutes == 35
                && (await ItemAsync(logItemId))?.Status == ItemStatus.Done,
                $"batch={logBatch} entries={logBatchInfo?.EntryCount} src={logStep?.SourceItemId}");

            var logUndo = logBatch is null ? null : await logs.UndoBatchAsync(logBatch.Value, force: false);
            var logGoalBack = await GoalAsync(logGoalId);
            check("P2-1 undo 含新 walked 字段的目标快照不误判冲突：目标回到原下一段 + 链接、walked 回空",
                logUndo is { Success: true } && logGoalBack.NextStep?.Title == "AI 自动推进的一段"
                && logGoalBack.NextStep?.Notes == "自动说明" && logGoalBack.NextStep?.EstimateMinutes == 35
                && logGoalBack.NextStepItemId == logItemId && logGoalBack.Walked.Count == 0,
                $"undo={logUndo?.Success} conflicts={string.Join(";", logUndo?.Conflicts ?? new List<string>())} next={logGoalBack.NextStep?.Title} link={logGoalBack.NextStepItemId}");

            // ---- 边界 1：自动推进后已经有新的下一段 → 不拿旧快照覆盖新计划 ----
            var (newNextGoalId, newNextItemId) = await NewScheduledAsync("已拆新一段目标", "旧的一段", "旧说明", 20);
            await repo.ToggleDoneAsync(newNextItemId);
            await goalRepo.OnItemCompletedAsync(newNextItemId);
            var (newNextSet, _) = await ExecAsync(new AiAction
            {
                Op = "set_goal_next_step", Id = newNextGoalId, NextStepTitle = "自动拆的新一段",
                NextStepNotes = "新说明", NextStepMinutes = 10
            }, "拆新一段");
            await repo.ToggleDoneAsync(newNextItemId); // 取消勾旧日程
            var newNextRollback = await goalRepo.OnItemUncompletedAsync(newNextItemId);
            var newNextGoalAfter = await GoalAsync(newNextGoalId);
            check("P2-1 边界：自动推进后已有新下一段 → 取消旧日程完成不回滚（不覆盖新计划；walked 保留自动那条）",
                newNextSet.Ok && newNextRollback.Count == 0
                && newNextGoalAfter.NextStep?.Title == "自动拆的新一段" && newNextGoalAfter.NextStep?.Notes == "新说明"
                && newNextGoalAfter.Walked.Count == 1 && newNextGoalAfter.Walked[^1].SourceItemId == newNextItemId,
                $"count={newNextRollback.Count} next={newNextGoalAfter.NextStep?.Title} walked={newNextGoalAfter.Walked.Count}");

            // ---- 边界 2：自动推进后目标又往前走了一步（手动做完了）→ 最近一条已走过不是它 → 不回滚 ----
            var (movedGoalId, movedItemId) = await NewScheduledAsync("往前走了一步目标", "先走的一段", null, 15);
            await repo.ToggleDoneAsync(movedItemId);
            await goalRepo.OnItemCompletedAsync(movedItemId);
            await ExecAsync(new AiAction { Op = "set_goal_next_step", Id = movedGoalId, NextStepTitle = "后走的一段" }, "下一段");
            await goalRepo.CompleteNextStepAsync(movedGoalId);
            var movedBefore = await GoalAsync(movedGoalId);
            await repo.ToggleDoneAsync(movedItemId); // 取消勾旧日程
            var movedRollback = await goalRepo.OnItemUncompletedAsync(movedItemId);
            var movedAfter = await GoalAsync(movedGoalId);
            check("P2-1 边界：自动推进后又有新的已走过（手动做完了）→ 取消旧日程完成不回滚（最近一条已走过不是它）",
                movedBefore.Walked.Count == 2 && movedRollback.Count == 0 && movedAfter.Walked.Count == 2
                && movedAfter.Walked[^1].Title == "后走的一段" && movedAfter.NextStep is null,
                $"before={movedBefore.Walked.Count} count={movedRollback.Count} after={movedAfter.Walked.Count}");

            // ---- 边界 3：非 Active 目标不参与回滚 ----
            var (pausedRollGoalId, pausedRollItemId) = await NewScheduledAsync("先放下后取消勾目标", "放下的一段", null, 10);
            await repo.ToggleDoneAsync(pausedRollItemId);
            await goalRepo.OnItemCompletedAsync(pausedRollItemId);
            await goalRepo.SetStatusAsync(pausedRollGoalId, ProjectStatus.Archived);
            await repo.ToggleDoneAsync(pausedRollItemId); // 取消勾
            var pausedRollback = await goalRepo.OnItemUncompletedAsync(pausedRollItemId);
            var pausedGoalAfter = await GoalAsync(pausedRollGoalId);
            check("P2-1 边界：非 Active（先放下）目标不参与回滚（返回空、walked 保留、NextStep 仍空）",
                pausedRollback.Count == 0 && pausedGoalAfter.Status == ProjectStatus.Archived
                && pausedGoalAfter.Walked.Count == 1 && pausedGoalAfter.Walked[^1].SourceItemId == pausedRollItemId
                && pausedGoalAfter.NextStep is null,
                $"count={pausedRollback.Count} status={pausedGoalAfter.Status} walked={pausedGoalAfter.Walked.Count}");

            // ============================================================
            // 五、P2-2 / N-3：UI「排到…」复用已排日程 + notes 预填（源码断言 + 仓储行为）
            // ============================================================
            static string Slice(string text, string from, string to)
            {
                var a = text.IndexOf(from, StringComparison.Ordinal);
                if (a < 0)
                {
                    return string.Empty;
                }

                var b = text.IndexOf(to, a + from.Length, StringComparison.Ordinal);
                return b < 0 ? text[a..] : text[a..b];
            }

            var goalsVm = ReadSrc(Path.Combine("DayManager.App", "Modules", "Goals", "GoalsViewModel.cs"));
            var itemEdit = ReadSrc(Path.Combine("DayManager.App", "Modules", "Schedule", "ItemEditPage.xaml.cs"));
            var paging = ReadSrc(Path.Combine("DayManager.App", "Modules", "Schedule", "MainViewModel.Paging.cs"));
            check("P2-2/N-3 源码定位：App 三个源码文件都读到（FindSrc 正常）",
                goalsVm.Length > 0 && itemEdit.Length > 0 && paging.Length > 0, $"src={src ?? "(null)"}");

            var schedBlock = Slice(goalsVm,
                "private async Task ScheduleNextStepAsync(GoalCardViewModel? card)",
                "private async Task PromptNextStepAsync");
            check("P2-2 GoalsViewModel.ScheduleNextStepAsync：NextStepItemId 指向的日程还在且为 Pending/InProgress → 把 existing 传给 ItemEditPage（编辑原条），不再传 null 新建",
                schedBlock.Length > 0
                && schedBlock.Contains("card.Goal.NextStepItemId is { } linkedItemId")
                && schedBlock.Contains("await _itemRepo.GetByIdAsync(linkedItemId)")
                && schedBlock.Contains("existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress)")
                && schedBlock.Contains("existing = null;")
                && Regex.IsMatch(schedBlock, @"new ItemEditPage\(\s*existing\s*,")
                && !Regex.IsMatch(schedBlock, @"new ItemEditPage\(\s*null\s*,"),
                schedBlock.Length == 0 ? "(未找到 ScheduleNextStepAsync)" : null);

            check("P2-2 复用读取走已有的注入字段 _itemRepo（不动 IItemStore）；指向已 Done / 已删 / 不存在 → existing=null 走新建",
                schedBlock.Contains("_itemRepo.GetByIdAsync(linkedItemId)")
                && !schedBlock.Contains("_items.GetByIdAsync")
                && schedBlock.Contains("existing = null;")
                && schedBlock.Contains("Item? existing = null;"),
                null);

            check("N-3 GoalsViewModel 把 next.Notes 作为 prefillNotes 传给 ItemEditPage；onSavedWithId 仍走 LinkAndReloadAsync",
                schedBlock.Contains("prefillNotes: next.Notes")
                && schedBlock.Contains("onSavedWithId: itemId => _ = LinkAndReloadAsync(goalId, itemId)"),
                null);

            var invokeCount = Regex.Matches(itemEdit, @"_onSavedWithId\?\.Invoke\(").Count;
            check("N-3 ItemEditPage：prefillNotes 仍在原参数位置（旧位置 / 命名调用不破坏）；新建分支把它填进 NotesEditor",
                itemEdit.Contains("Action<Guid>? onSavedWithId = null, string? prefillNotes = null,")
                && itemEdit.Contains("NotesEditor.Text = prefillNotes")
                && itemEdit.IndexOf("onSavedWithId = null", StringComparison.Ordinal)
                < itemEdit.IndexOf("prefillNotes = null", StringComparison.Ordinal)
                && Regex.IsMatch(itemEdit, @"if \(!string\.IsNullOrWhiteSpace\(prefillNotes\)\)\s*\{\s*NotesEditor\.Text = prefillNotes;\s*\}")
                && itemEdit.Contains("DayPeriod.Write(NotesEditor.Text")
                && itemEdit.Contains("_items.UpdateDetailsAsync(created.Id, TitleEntry.Text, notes, estimate, priority)"),
                null);

            check("P2-2 编辑已有日程保存时也回调 onSavedWithId（新建 + 编辑各一处，均带回 Id）→ 现有编辑路径保存后即 LinkAndReloadAsync 挂回",
                invokeCount == 2 && itemEdit.Contains("_onSavedWithId?.Invoke(_itemId.Value)"),
                $"invokeCount={invokeCount}");

            var toggleBlock = Slice(paging,
                "private async Task ToggleCompleteAsync(ItemViewModel item)",
                "item.Update(updated);");
            var doneAt = toggleBlock.IndexOf("await _goals.OnItemCompletedAsync(item.Id);", StringComparison.Ordinal);
            var elseAt = toggleBlock.IndexOf("else if (_goals is not null)", StringComparison.Ordinal);
            var undoneAt = toggleBlock.IndexOf("await _goals.OnItemUncompletedAsync(item.Id);", StringComparison.Ordinal);
            var floatingAt = toggleBlock.IndexOf("if (wasFloating || wasSkipped ||", StringComparison.Ordinal);
            check("P2-1 接线 MainViewModel.ToggleCompleteAsync：Done → OnItemCompletedAsync；否则（else if _goals）→ OnItemUncompletedAsync；都在 wasFloating/wasSkipped 重查分支之前",
                doneAt >= 0 && elseAt > doneAt && undoneAt > elseAt && floatingAt > undoneAt
                && toggleBlock.Contains("if (updated.Status == ItemStatus.Done && _goals is not null)"),
                $"doneAt={doneAt} elseAt={elseAt} undoneAt={undoneAt} floatingAt={floatingAt}");

            // ---- P2-2 行为（仓储层）：同一段改期只改原条、不新增第二条；连排两次仍一条 ----
            var (reuseGoalId, _) = await NewScheduledAsync("复用排程目标", "复用的一段", "复用说明", 20);
            var reuseItemId = (await GoalAsync(reuseGoalId)).NextStepItemId!.Value;
            var reuseRows0 = await GoalItemRowsAsync(reuseGoalId);

            // 模拟 UI 编辑已有日程保存（ItemEditPage 编辑分支：UpdateDetailsAsync + SaveScheduleAsync + onSavedWithId → LinkNextStepItemAsync）。
            await repo.UpdateDetailsAsync(reuseItemId, "复用的一段（改了）", "复用说明", 20, Priority.Normal);
            await repo.SaveScheduleAsync(reuseItemId, dayB, new TimeSpan(10, 30, 0), null, ItemShape.Timed, false, null);
            await goalRepo.LinkNextStepItemAsync(reuseGoalId, reuseItemId);
            var reuseItem1 = await ItemAsync(reuseItemId);
            var reuseRows1 = await GoalItemRowsAsync(reuseGoalId);
            check("P2-2 行为：编辑已排日程（改期到另一天 10:30 + 改标题）只改原条 —— 同目标日程数不增、Id 不变、链接仍指原条",
                reuseItem1 is not null && reuseItem1.Id == reuseItemId
                && reuseItem1.StartAt?.ToLocalTime() == dayB.ToDateTime(new TimeOnly(10, 30))
                && reuseItem1.Title == "复用的一段（改了）"
                && reuseRows1 == reuseRows0 && reuseRows1 == 1
                && (await GoalAsync(reuseGoalId)).NextStepItemId == reuseItemId,
                $"rows {reuseRows0}->{reuseRows1} start={reuseItem1?.StartAt} title={reuseItem1?.Title}");

            // AI 路径（仓储 ScheduleNextStepAsync）复用同一条：连排两次仍一条。
            var (reuseAiOut, _) = await ExecAsync(new AiAction
            {
                Op = "schedule_next_step", Id = reuseGoalId,
                Date = dayB.AddDays(1).ToString("yyyy-MM-dd"), Time = "11:00"
            }, "再排一次");
            var reuseRows2 = await GoalItemRowsAsync(reuseGoalId);
            var reuseItem2 = await ItemAsync(reuseItemId);
            check("P2-2 行为：再排一次（AI 路径 ScheduleNextStepAsync）复用同一条 → 改期到 11:00、仍 1 条、不产生第二条",
                reuseAiOut.Ok && reuseAiOut.Id == reuseItemId && reuseRows2 == 1
                && reuseItem2?.StartAt?.ToLocalTime() == dayB.AddDays(1).ToDateTime(new TimeOnly(11, 0))
                && (await GoalAsync(reuseGoalId)).NextStepItemId == reuseItemId,
                $"rows={reuseRows2} itemId={reuseAiOut.Id} expect={reuseItemId}");

            // 指向的日程已 Done → 仓储走新建（UI 侧同样 existing=null → 新建）；旧日程原样保留。
            var (doneLinkedGoalId, doneLinkedItemId) = await NewScheduledAsync("已完成后重排目标", "重排的一段", null, 15);
            await repo.ToggleDoneAsync(doneLinkedItemId); // 只把日程勾完成（不触发自动推进，保持链接仍在）
            var (relinkOut, _) = await ExecAsync(new AiAction
            {
                Op = "schedule_next_step", Id = doneLinkedGoalId,
                Date = dayB.ToString("yyyy-MM-dd"), Time = "14:00"
            }, "完成后重排");
            var relinkGoal = await GoalAsync(doneLinkedGoalId);
            var doneLinkedRows = await GoalItemRowsAsync(doneLinkedGoalId);
            check("P2-2 行为：指向的日程已 Done → 走新建（旧日程保留）；目标改挂新条；两条并存",
                relinkOut.Ok && relinkOut.Id is not null && relinkOut.Id != doneLinkedItemId
                && relinkGoal.NextStepItemId == relinkOut.Id && doneLinkedRows == 2
                && (await ItemAsync(doneLinkedItemId))?.Status == ItemStatus.Done
                && (await ItemAsync(relinkOut.Id!.Value))?.Status == ItemStatus.Pending,
                $"rows={doneLinkedRows} old={doneLinkedItemId} new={relinkOut.Id}");
        }
        finally
        {
            foreach (var path in new[] { dbFile, dbFile + "-wal", dbFile + "-shm", dbFile + "-journal" })
            {
                try
                {
                    File.Delete(path);
                }
                catch
                {
                    // 临时库删不掉不影响结果。
                }
            }
        }
    }

    // ==================================================================
    // 小工具
    // ==================================================================

    /// <summary>
    /// 从 BuildLine 的 `路标: 1. [id=…] 标题 ○ | 2. [id=…] 标题 ✓ …` 里解析出每站 (id, title, done)。
    /// 用来模拟模型「读 query 文本 → 回传 set_goal_milestones」，不依赖 Goal 对象本身。
    /// </summary>
    private static List<(Guid Id, string Title, bool Done)> ParseMilestonesFromLine(string line)
    {
        var result = new List<(Guid Id, string Title, bool Done)>();
        const string marker = "路标: ";
        var start = line.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return result;
        }

        start += marker.Length;
        var end = line.Length;
        foreach (var terminator in new[] { " | 已走过:", " | 下一段:" })
        {
            var at = line.IndexOf(terminator, start, StringComparison.Ordinal);
            if (at >= 0 && at < end)
            {
                end = at;
            }
        }

        var section = line[start..end];
        foreach (var part in section.Split(" | "))
        {
            var m = Regex.Match(part, @"^(\d+)\. \[id=([0-9a-fA-F\-]{36})\] (.*) ([✓○])$");
            if (!m.Success)
            {
                continue;
            }

            result.Add((Guid.Parse(m.Groups[2].Value), m.Groups[3].Value, m.Groups[4].Value == "✓"));
        }

        return result;
    }

    /// <summary>
    /// 静态检查：GoalTools.cs 里每个 `Fail(` 调用都必须恰好 3 个顶层参数（op, 用户短句, 模型原文）。
    /// 跳过注释、方法定义与字符串字面量；用来兜住「某个失败分支漏写 ModelDetail」。
    /// </summary>
    private static (int Calls, List<string> Bad) ScanFailCalls(string source)
    {
        var bad = new List<string>();
        var calls = 0;
        var i = 0;
        while ((i = source.IndexOf("Fail(", i, StringComparison.Ordinal)) >= 0)
        {
            var start = i;
            i += "Fail(".Length;

            // 跳过方法定义 `Fail(string op, string userText, string modelDetail)` 与注释里的说明。
            if (source.AsSpan(i).StartsWith("string op", StringComparison.Ordinal))
            {
                continue;
            }

            var lineStart = source.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
            var prefix = source.Substring(lineStart, start - lineStart).TrimStart();
            if (prefix.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // 扫到配对的右括号，数顶层逗号（忽略字符串 / 字符字面量里的括号与逗号）。
            var depth = 1;
            var commas = 0;
            var j = i;
            var inString = false;
            var verbatim = false;
            var inChar = false;
            while (j < source.Length && depth > 0)
            {
                var c = source[j];
                if (inString)
                {
                    if (verbatim)
                    {
                        if (c == '"' && j + 1 < source.Length && source[j + 1] == '"')
                        {
                            j += 2;
                            continue;
                        }

                        if (c == '"')
                        {
                            inString = false;
                        }
                    }
                    else
                    {
                        if (c == '\\')
                        {
                            j += 2;
                            continue;
                        }

                        if (c == '"')
                        {
                            inString = false;
                        }
                    }
                }
                else if (inChar)
                {
                    if (c == '\\')
                    {
                        j += 2;
                        continue;
                    }

                    if (c == '\'')
                    {
                        inChar = false;
                    }
                }
                else
                {
                    if (c == '@' && j + 1 < source.Length && source[j + 1] == '"')
                    {
                        verbatim = true;
                        inString = true;
                        j += 2;
                        continue;
                    }

                    if (c == '"')
                    {
                        verbatim = false;
                        inString = true;
                    }
                    else if (c == '\'')
                    {
                        inChar = true;
                    }
                    else if (c == '(')
                    {
                        depth++;
                    }
                    else if (c == ')')
                    {
                        depth--;
                    }
                    else if (c == ',' && depth == 1)
                    {
                        commas++;
                    }
                }

                j++;
            }

            calls++;
            if (commas != 2)
            {
                var snippet = source.Substring(start, Math.Min(140, Math.Max(0, j - start)))
                    .Replace("\r", " ").Replace("\n", " ");
                bad.Add($"{commas + 1} 参: {snippet}");
            }

            i = j;
        }

        return (calls, bad);
    }

    private static string? FindSrc()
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
}

/// <summary>GoalTools 包的临时 SQLite 工厂（独立于 Program.cs 的 TestFactory，避免跨文件依赖）。</summary>
internal sealed class FixGoalToolsFactory(string dbFile) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext()
    {
        // Pooling=False：每次用完就释放文件句柄，测试结束能立刻删掉临时库（不留下 -wal / 锁文件）。
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbFile};Pooling=False")
            .Options;
        return new AppDbContext(options);
    }
}
