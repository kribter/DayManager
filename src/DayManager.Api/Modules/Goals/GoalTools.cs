using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Schedule;
using DayManager.Data.Common;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Api.Modules.Goals;

/// <summary>
/// 目标（2026-12-20 第二刀）的 AI 工具：读目标 + 7 个写工具。
///
/// 【和 ItemTools 的分工】
///   - 写操作：create_goal / update_goal / set_goal_milestones / set_goal_next_step /
///     schedule_next_step / complete_next_step / delete_goal —— 都在这里执行、写 ActionLog。
///   - 读操作 query_goals：由 AgentService 在「读工具回喂」那一轮调用本类的
///     <see cref="QueryForModelAsync"/> / <see cref="FormatForModel(Goal, DateOnly)"/>，
///     不进 <see cref="ExecuteAsync"/>（读不能当写执行）。
///   - delete_goal 是高影响操作：权限门 / 两轮确认由 AgentService 先挡；本类再兜一道
///     Confirmed != true 就拒绝（纵深防御，不依赖调用方记得检查）。
///
/// 【三条原则和 ItemTools 完全一致】
///   1. 每一步留可撤销痕迹：执行前拍 GoalSnapshot，执行后拍 GoalSnapshot；新建 before=null，
///      删除 after 带 IsDeleted=true。schedule_next_step / complete_next_step 动了日程时，
///      还把那条 item 的 ItemSnapshot 一起塞进同一个撤销批次（混用 TargetType "items" + "goals"）。
///   2. 不猜：缺 id / 找不到 / 日期时刻解析失败 / 空标题 / 超长 / 路标 id 不属于这个目标 → 明确 Fail。
///   3. 整批共用一个批次号：可选 batchId 让 lead 把 ItemTools 的那批和本类这批并成一次撤销。
///
/// 【失败文案分两层（P1-F）】
/// 所有失败都走 Fail(op, 用户可读短句, 模型原文)：
///   - Detail 是给用户看的一句话：不含工具名 / 参数名 / id / 内部指令（App 会在前面加「没做成：」原样显示）；
///   - ModelDetail 是给模型的原文：工具名、参数格式（yyyy-MM-dd / HH:mm）、该先查什么、重试指引都放这里；
///   模型侧统一读 ModelDetail ?? Detail（见 AgentService）。
///
/// 【query_goals 的文本格式（P1-A / N-1）】
/// 路标逐站输出 `序号. [id=<路标 id>] 标题 ○/✓`：已完成 / 未完成都带 id，标题不截断（最长 100 字原样输出）。
/// 模型改路标时把原 id 和原 title 一起回传，set_goal_milestones 才能保留 Done / DoneAt、
/// 不把已完成路标误记进已走过，也不把 41–100 字的长标题截短。
///
/// 【为什么日期/时刻解析是复制 ItemTools 的，而不是共用】
/// 那几个 helper 是 ItemTools 的 private static；改它们要动别人的文件（lead 所有）。
/// 这一刀约定不改 ItemTools，所以把同一套认法（yyyy-MM-dd + HH:mm + 中文口语时刻）抄了一份，
/// 保证「目标 DDL 的时刻」和「日程的时刻」认得一样多。将来合并时抽到 Core 即可。
/// </summary>
public sealed partial class GoalTools : IToolHandler
{
    public string ModuleName => "goals";

    public bool CanHandle(string op) => op?.Trim().ToLowerInvariant() is
        "create_goal" or "update_goal" or "set_goal_milestones" or "set_goal_next_step"
        or "schedule_next_step" or "complete_next_step" or "delete_goal";
    private const int MaxNameLength = 200;
    private const int MaxWhyLength = 2000;
    private const int MaxMilestoneTitleLength = 100;
    private const int MaxMilestones = 8;
    private const int MaxNextStepTitleLength = 200;
    private const int MaxNextStepNotesLength = 2000;
    private const int MaxEstimateMinutes = 600;
    private const int MaxQueryRows = 20;
    private const int MaxWalkedInLine = 15;

    private readonly GoalRepository _goals;
    private readonly ItemRepository _items;
    private readonly ActionLogRepository _logs;

    public GoalTools(GoalRepository goals, ItemRepository items, ActionLogRepository logs)
    {
        _goals = goals;
        _items = items;
        _logs = logs;
    }

    // ==================================================================
    // 写：执行一批目标动作
    // ==================================================================

    /// <summary>
    /// 执行一批目标写动作。返回每条的结果 + 批次号（没有任何实际改动时为 null）。
    ///
    /// <paramref name="batchId"/>：可选。lead 把 ItemTools 那一批的批次号传进来时，
    /// 这批目标日志会挂到同一个撤销批次上（同一轮 item + goal 混合改动，一次撤销全回来）。
    /// 不传就自己新开一批。
    /// </summary>
    public async Task<(List<ActionOutcome> Outcomes, Guid? BatchId)> ExecuteAsync(
        IReadOnlyList<AiAction> actions,
        string summary,
        CancellationToken ct = default,
        Guid? batchId = null)
    {
        var outcomes = new List<ActionOutcome>();
        var entries = new List<ActionLogRepository.ActionEntry>();

        foreach (var action in actions)
        {
            var op = action.Op?.Trim().ToLowerInvariant() ?? string.Empty;

            // 读工具不归写执行器：query_goals 要先查、把结果回喂给模型，模型再决定写什么。
            // 万一漏到这里，明确拒绝（不把它当成写操作，也不静默跳过）。
            if (op == "query_goals")
            {
                outcomes.Add(Fail(op,
                    "这是一条查询，不能当修改执行；没有改动任何东西。",
                    "query_goals 是只读查询，不能当写操作执行；应先用 query_goals 查、把结果回喂后再发写动作。"));
                continue;
            }

            // 执行前：把目标现在的样子拍下来。新建没有「之前」（beforeJson=null，撤销=软删）。
            // create_goal 不看 Id（给了也当新建，不拿旧目标当 before）。
            var before = op != "create_goal" && action.Id.HasValue
                ? await _goals.GetByIdAsync(action.Id.Value, ct)
                : null;
            var beforeJson = before is null ? null : JsonSerializer.Serialize(GoalSnapshot.From(before));

            var (outcome, after, extraEntries) = await ApplyOneAsync(action, op, before, ct);

            if (outcome.Ok)
            {
                if (after is not null)
                {
                    var afterJson = JsonSerializer.Serialize(GoalSnapshot.From(after));
                    // before 和 after 一模一样（例如 set 成同样的值）→ 不算改动、不写日志，
                    // 免得撤销列表里冒出「撤了等于没撤」的空批次。
                    if (!string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
                    {
                        entries.Add(new ActionLogRepository.ActionEntry(
                            ToActionType(op), after.Id, beforeJson, afterJson, "goals"));
                    }
                }

                if (extraEntries is not null)
                {
                    entries.AddRange(extraEntries);
                }
            }

            outcomes.Add(outcome);
        }

        Guid? resultBatchId = null;
        if (entries.Count > 0)
        {
            resultBatchId = await _logs.LogBatchAsync(ActionActor.Ai, entries, summary, ct, batchId);
        }

        return (outcomes, resultBatchId);
    }

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        ApplyOneAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        switch (op)
        {
            case "create_goal":
                return await CreateGoalAsync(action, op, ct);

            case "update_goal":
                return await UpdateGoalAsync(action, op, before, ct);

            case "set_goal_milestones":
                return await SetGoalMilestonesAsync(action, op, before, ct);

            case "set_goal_next_step":
                return await SetGoalNextStepAsync(action, op, before, ct);

            case "schedule_next_step":
                return await ScheduleGoalNextStepAsync(action, op, before, ct);

            case "complete_next_step":
                return await CompleteGoalNextStepAsync(action, op, before, ct);

            case "delete_goal":
                return await DeleteGoalAsync(action, op, before, ct);

            default:
                var unknown = string.IsNullOrEmpty(op) ? "(空)" : action.Op?.Trim() ?? op;
                return (Fail(unknown,
                    "不认识这个操作；没有改动任何东西。",
                    "不认识这个操作。写工具只有：create_goal / update_goal / set_goal_milestones / "
                    + "set_goal_next_step / schedule_next_step / complete_next_step / delete_goal。"), null, null);
        }
    }
}
