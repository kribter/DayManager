using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;
using DayManager.Data.Snapshots;

namespace DayManager.Api.Services;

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
public sealed class GoalTools
{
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

    // ---------- create_goal ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        CreateGoalAsync(AiAction action, string op, CancellationToken ct)
    {
        var name = action.Title?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return (Fail(op, "没给目标名称，建不出来。",
                "没给目标名称（title），建不出来。"), null, null);
        }

        if (name.Length > MaxNameLength)
        {
            return (Fail(op, $"目标名称太长了（{name.Length} 字），最多 {MaxNameLength} 字，没建成。",
                $"目标名称太长了（{name.Length} 字），最多 {MaxNameLength} 字（title）。"), null, null);
        }

        string? why = null;
        if (action.Why is not null)
        {
            var cleanWhy = action.Why.Trim();
            if (cleanWhy.Length > MaxWhyLength)
            {
                return (Fail(op, $"「为什么」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字，没建成。",
                    $"「为什么 / 终点」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字（why）。"), null, null);
            }

            why = cleanWhy.Length == 0 ? null : cleanWhy;
        }

        // ---- 截止日 + 时刻 ----
        var dueDateRaw = action.DueDate?.Trim();
        DateOnly? dueDay = null;
        if (!string.IsNullOrEmpty(dueDateRaw) && !IsNone(dueDateRaw!))
        {
            dueDay = ParseDate(dueDateRaw);
            if (dueDay is null)
            {
                return (Fail(op, "截止日没看懂，没建成。",
                    $"截止日「{dueDateRaw}」看不懂，要写成 yyyy-MM-dd（dueDate）。"), null, null);
            }
        }

        var dueTimeRaw = action.DueTime?.Trim();
        TimeSpan? dueTime = null;
        if (!string.IsNullOrEmpty(dueTimeRaw))
        {
            dueTime = ParseTime(dueTimeRaw);
            if (dueTime is null)
            {
                return (Fail(op, "截止时刻没看懂，没建成。",
                    $"截止时刻「{dueTimeRaw}」看不懂，要写成 HH:mm（dueTime）。"), null, null);
            }
        }

        if (dueTime is not null && dueDay is null)
        {
            return (Fail(op, "只给了时刻、没给日期，没建成。",
                "给了 dueTime 就要同时给 dueDate（要截止到哪一天几点）。"), null, null);
        }

        DateTimeOffset? deadline = null;
        if (dueDay is not null)
        {
            deadline = dueTime is null
                ? EndOfDay(dueDay.Value)
                : StartOfDay(dueDay.Value).Add(dueTime.Value);
        }

        // ---- 路标 ----
        List<GoalMilestone>? milestones = null;
        if (action.Milestones is not null)
        {
            if (action.Milestones.Count > MaxMilestones)
            {
                return (Fail(op, $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个），没建成。",
                    $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个，milestones）。"), null, null);
            }

            var built = new List<GoalMilestone>();
            for (var i = 0; i < action.Milestones.Count; i++)
            {
                var m = action.Milestones[i];
                var mTitle = m?.Title?.Trim() ?? string.Empty;
                if (mTitle.Length == 0)
                {
                    return (Fail(op, $"第 {i + 1} 个路标没写名字，没建成。",
                        $"第 {i + 1} 个路标没给 title。"), null, null);
                }

                if (mTitle.Length > MaxMilestoneTitleLength)
                {
                    return (Fail(op, $"第 {i + 1} 个路标标题太长了（{mTitle.Length} 字），最多 {MaxMilestoneTitleLength} 字，没建成。",
                        $"第 {i + 1} 个路标标题太长了（{mTitle.Length} 字），最多 {MaxMilestoneTitleLength} 字（milestones[{i}].title）。"), null, null);
                }

                // 新建时允许直接给已点到（用户录「已经在途」的目标）；没给 DoneAt 的由仓储补 now。
                var done = m?.Done == true;
                built.Add(new GoalMilestone
                {
                    Id = Guid.NewGuid(),
                    Title = mTitle,
                    Done = done,
                    DoneAt = done ? DateTimeOffset.Now : null
                });
            }

            milestones = built;
        }

        // ---- 下一段（只给第一段；不给也允许，先把目标建起来） ----
        GoalNextStep? nextStep = null;
        if (action.NextStepTitle is not null)
        {
            var nextTitle = action.NextStepTitle.Trim();
            if (nextTitle.Length == 0)
            {
                return (Fail(op, "下一段的名字是空的，没建成。",
                    "给了 nextStepTitle 但是空的；下一段要有一句话的名字（不想给就别传 nextStepTitle）。"), null, null);
            }

            if (nextTitle.Length > MaxNextStepTitleLength)
            {
                return (Fail(op, $"下一段标题太长了（{nextTitle.Length} 字），最多 {MaxNextStepTitleLength} 字，没建成。",
                    $"下一段标题太长了（{nextTitle.Length} 字），最多 {MaxNextStepTitleLength} 字（nextStepTitle）。"), null, null);
            }

            var notes = NormalizeNotes(action.NextStepNotes, out var notesError);
            if (notesError is not null)
            {
                return (Fail(op, notesError, notesError), null, null);
            }

            if (action.NextStepMinutes is { } minutes && (minutes < 1 || minutes > MaxEstimateMinutes))
            {
                return (Fail(op, $"下一段的预计时长要在 1–{MaxEstimateMinutes} 分钟之间（这次是 {minutes} 分钟），没建成。",
                    $"nextStepMinutes 要在 1–{MaxEstimateMinutes} 之间（这次是 {minutes}）。"), null, null);
            }

            nextStep = new GoalNextStep
            {
                Title = nextTitle,
                Notes = notes,
                EstimateMinutes = action.NextStepMinutes
            };
        }
        else if (action.NextStepNotes is not null || action.NextStepMinutes is not null)
        {
            return (Fail(op, "没给下一段的名字，却给了说明或预计时长，没建成。",
                "给了 nextStepNotes / nextStepMinutes，却没给 nextStepTitle；下一段要先有标题。"), null, null);
        }

        var created = await _goals.CreateAsync(name, why, deadline, milestones, nextStep, ct);

        var bits = new List<string> { $"{created.TotalMilestones} 站路标" };
        bits.Add(created.NextStep is null ? "还没定下一段" : $"下一段：{created.NextStep.Title}");
        if (created.Deadline is { } d)
        {
            bits.Add("截止 " + DeadlineText(d, DateOnly.FromDateTime(DateTime.Now)));
        }

        var detail = $"已建目标：{created.Name}（{string.Join("，", bits)}）";
        return (Ok(op, created.Id, created.Name, detail), created, null);
    }

    // ---------- update_goal ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        UpdateGoalAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        // ---------- 先把所有参数校验完，再动库 ----------
        // 【为什么先校验后写】update_goal 是部分更新；如果边校验边写，
        // 后面的参数不合法就会留下一个「改了一半」的目标。全部过了再写，失败就一点没动。

        var titleGiven = action.Title is not null;
        string? newTitle = null;
        if (titleGiven)
        {
            newTitle = action.Title!.Trim();
            if (newTitle.Length == 0)
            {
                return (Fail(op, "目标名称不能改成空的，没改成。",
                    "目标名称不能改成空的（不想改就别传 title）。"), null, null);
            }

            if (newTitle.Length > MaxNameLength)
            {
                return (Fail(op, $"目标名称太长了（{newTitle.Length} 字），最多 {MaxNameLength} 字，没改成。",
                    $"目标名称太长了（{newTitle.Length} 字），最多 {MaxNameLength} 字（title）。"), null, null);
            }
        }

        var whyGiven = action.Why is not null;
        string? newWhy = null;
        if (whyGiven)
        {
            var cleanWhy = action.Why!.Trim();
            if (cleanWhy.Length > MaxWhyLength)
            {
                return (Fail(op, $"「为什么」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字，没改成。",
                    $"「为什么 / 终点」太长了（{cleanWhy.Length} 字），最多 {MaxWhyLength} 字（why）。"), null, null);
            }

            newWhy = cleanWhy.Length == 0 ? null : cleanWhy;
        }

        // ---- 截止：dueDate（"" / "none" = 清空）、dueTime（和 dueDate 一起，或只给时刻改现有日期） ----
        var dueDateRaw = action.DueDate?.Trim();
        var dueDateGiven = action.DueDate is not null;
        var dueDateIsClear = dueDateGiven && (string.IsNullOrEmpty(dueDateRaw) || IsNone(dueDateRaw!));

        DateOnly? newDueDay = null;
        if (dueDateGiven && !dueDateIsClear)
        {
            newDueDay = ParseDate(dueDateRaw);
            if (newDueDay is null)
            {
                return (Fail(op, "截止日没看懂，没改成。",
                    $"截止日「{dueDateRaw}」看不懂，要写成 yyyy-MM-dd（清空用 \"\" 或 \"none\"；dueDate）。"), null, null);
            }
        }

        var dueTimeRaw = action.DueTime?.Trim();
        TimeSpan? newDueTime = null;
        if (!string.IsNullOrEmpty(dueTimeRaw))
        {
            newDueTime = ParseTime(dueTimeRaw);
            if (newDueTime is null)
            {
                return (Fail(op, "截止时刻没看懂，没改成。",
                    $"截止时刻「{dueTimeRaw}」看不懂，要写成 HH:mm（dueTime）。"), null, null);
            }
        }

        var deadlineGiven = false;
        DateTimeOffset? newDeadline = null;

        if (dueDateIsClear)
        {
            if (newDueTime is not null)
            {
                return (Fail(op, "要清空截止日的时候不能再给时刻，没改成。",
                    "dueDate 要清空时不能再给 dueTime。"), null, null);
            }

            deadlineGiven = true;
            newDeadline = null;
        }
        else if (dueDateGiven)
        {
            deadlineGiven = true;
            // 只给日期 → 当天 23:59:59.999（没具体时刻）；给了时刻 → 那天的那个时刻。
            newDeadline = newDueTime is null
                ? EndOfDay(newDueDay!.Value)
                : StartOfDay(newDueDay!.Value).Add(newDueTime.Value);
        }
        else if (newDueTime is not null)
        {
            if (before.Deadline is null)
            {
                return (Fail(op, "这个目标还没定截止日，只给时刻不知道该改哪一天，没改成。",
                    "这个目标还没定截止日；只给 dueTime 不知道该改哪一天，请同时给 dueDate。"), null, null);
            }

            var existingLocal = before.Deadline.Value.ToLocalTime();
            var existingDay = DateOnly.FromDateTime(existingLocal.DateTime);
            deadlineGiven = true;
            newDeadline = StartOfDay(existingDay).Add(newDueTime.Value);
        }

        // ---- 状态 ----
        ProjectStatus? newStatus = null;
        if (action.Status is not null)
        {
            if (!TryParseGoalStatus(action.Status, out var parsedStatus))
            {
                return (Fail(op, "状态没看懂，只能是进行中、先放下或已达成，没改成。",
                    $"状态「{action.Status.Trim()}」不认识。只能用：active（进行中）/ paused（先放下）/ achieved（已达成）。"), null, null);
            }

            newStatus = parsedStatus;
        }

        if (!titleGiven && !whyGiven && !deadlineGiven && newStatus is null)
        {
            return (Fail(op, "没说要改什么，没改成。",
                "什么都没给：update_goal 至少要给 title / why / dueDate / dueTime / status 中的一样。"), null, null);
        }

        // ---------- 校验都过了，开始写 ----------
        var after = before;
        var changes = new List<string>();
        var wrote = false;

        if (titleGiven && !string.Equals(newTitle, before.Name, StringComparison.Ordinal))
        {
            var renamed = await _goals.RenameAsync(id, newTitle!, ct);
            if (renamed is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（RenameAsync）。"), null, null);
            }

            after = renamed;
            wrote = true;
            changes.Add($"名称改为「{newTitle}」");
        }

        if (whyGiven && !string.Equals(newWhy, before.Why, StringComparison.Ordinal))
        {
            var updated = await _goals.SetWhyAsync(id, newWhy, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetWhyAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add(newWhy is null ? "清空了「为什么」" : "更新了「为什么」");
        }

        if (deadlineGiven && newDeadline != before.Deadline)
        {
            var updated = await _goals.SetDeadlineAsync(id, newDeadline, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetDeadlineAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add(newDeadline is null
                ? "清空了截止日"
                : "截止改为 " + DeadlineText(newDeadline.Value, DateOnly.FromDateTime(DateTime.Now)));
        }

        if (newStatus is { } status && status != before.Status)
        {
            var updated = await _goals.SetStatusAsync(id, status, ct);
            if (updated is null)
            {
                return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                    $"找不到这个目标（{id}），可能刚被删了（SetStatusAsync）。"), null, null);
            }

            after = updated;
            wrote = true;
            changes.Add($"状态改为「{status.ToDisplayName()}」");
        }

        if (!wrote)
        {
            // 给了值但和原来一样：如实说「没变化」，不假装改过，也不写一条空日志。
            return (Ok(op, before.Id, before.Name, $"目标「{before.Name}」没有变化（给的值和原来一样）。"), before, null);
        }

        var detail = $"已改目标「{after.Name}」：{string.Join("；", changes)}";
        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- set_goal_milestones ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        SetGoalMilestonesAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标的路标，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (action.Milestones is null)
        {
            return (Fail(op, "没给路标列表，没改成。",
                "没给 milestones。要传一份完整、有序的路标列表（空数组 = 清空路标）。"), null, null);
        }

        if (action.Milestones.Count > MaxMilestones)
        {
            return (Fail(op, $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个），没改成。",
                $"路标最多 {MaxMilestones} 个（这次给了 {action.Milestones.Count} 个，milestones）。"), null, null);
        }

        var oldById = before.Milestones
            .GroupBy(m => m.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<Guid>();
        var next = new List<GoalMilestone>();

        for (var i = 0; i < action.Milestones.Count; i++)
        {
            var m = action.Milestones[i];
            var title = m?.Title?.Trim() ?? string.Empty;
            if (title.Length == 0)
            {
                return (Fail(op, $"第 {i + 1} 个路标没写名字，没改成。",
                    $"第 {i + 1} 个路标没给 title。"), null, null);
            }

            if (title.Length > MaxMilestoneTitleLength)
            {
                return (Fail(op, $"第 {i + 1} 个路标标题太长了（{title.Length} 字），最多 {MaxMilestoneTitleLength} 字，没改成。",
                    $"第 {i + 1} 个路标标题太长了（{title.Length} 字），最多 {MaxMilestoneTitleLength} 字（milestones[{i}].title）。"), null, null);
            }

            Guid milestoneId;
            if (m?.Id is { } givenId && givenId != Guid.Empty)
            {
                // 带了 id 就必须是**这个目标现有的**路标：模型编一个 id 过来，按「新增」处理会悄悄多一站，
                // 按「保留」处理又找不到原来那站的状态——两种都是猜。明确报错让它先 query_goals 拿真 id。
                if (!oldById.ContainsKey(givenId))
                {
                    return (Fail(op,
                        "路标没对上，没改成；可以让我先查一下当前目标再改。",
                        $"第 {i + 1} 个路标的 id（{givenId}）不属于这个目标。新增路标不要带 id；保留原路标要带 query_goals 里的原 id。"), null, null);
                }

                if (!seen.Add(givenId))
                {
                    return (Fail(op,
                        "路标有重复，没改成；可以让我先查一下当前目标再改。",
                        $"路标 id 重复了（{givenId}）。每个已有路标只能出现一次；请先 query_goals 核对原 id。"), null, null);
                }

                milestoneId = givenId;
            }
            else
            {
                do
                {
                    milestoneId = Guid.NewGuid();
                } while (oldById.ContainsKey(milestoneId) || seen.Contains(milestoneId));

                seen.Add(milestoneId);
            }

            GoalMilestone? old = oldById.TryGetValue(milestoneId, out var found) ? found : null;

            // done 没给 = 沿用原来的状态（新增默认未点亮）；给了就按给的来（false = 取消点亮）。
            var done = m?.Done ?? old?.Done ?? false;
            var doneAt = done ? (old?.DoneAt ?? DateTimeOffset.Now) : (DateTimeOffset?)null;

            next.Add(new GoalMilestone
            {
                Id = milestoneId,
                Title = title,
                Done = done,
                DoneAt = doneAt
            });
        }

        var after = await _goals.SetMilestonesAsync(id, next, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（SetMilestonesAsync）。"), null, null);
        }

        // 被移出地图且原已完成的路标：仓储会记进已走过；这里在结果里说明一声，别让用户以为记录丢了。
        var removedDone = before.Milestones.Count(m => m.Done && next.All(x => x.Id != m.Id));

        string detail;
        if (after.TotalMilestones == 0)
        {
            detail = $"路标已更新：「{after.Name}」现在没有路标（已清空）";
        }
        else
        {
            var marks = after.Milestones.Select((m, i) => $"{i + 1}. {m.Title}{(m.Done ? " ✓" : " ○")}");
            detail = $"路标已更新：「{after.Name}」共 {after.TotalMilestones} 站（已到 {after.DoneMilestoneCount}/{after.TotalMilestones}）："
                     + string.Join(" → ", marks);
        }

        if (removedDone > 0)
        {
            detail += $"；移除了 {removedDone} 个已完成路标，已记入已走过";
        }

        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- set_goal_next_step ----------

    /// <summary>
    /// 换 / 清下一段（P2-5a）：省略 nextStepNotes / nextStepMinutes（null）→ 沿用旧下一段的说明 / 预计分钟
    /// （和界面「换一段 / 拆小一点」的 keepMeta 一致：换标题不意味着备注 / 估时作废）；
    /// 显式给 "" / 0 → 清空；给新值 → 用新值。before.NextStep 为 null（本来没下一段）时「沿用」即 null。
    /// </summary>
    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        SetGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要改哪个目标的下一段，没改成。",
                "没给要改哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (action.NextStepTitle is null)
        {
            return (Fail(op, "没给下一段的名字，没改成。",
                "没给 nextStepTitle（新的下一段是什么）。"), null, null);
        }

        var title = action.NextStepTitle.Trim();
        if (title.Length == 0)
        {
            return (Fail(op, "下一段的名字是空的，没改成。",
                "nextStepTitle 是空的；下一段要有一句话的名字。"), null, null);
        }

        if (title.Length > MaxNextStepTitleLength)
        {
            return (Fail(op, $"下一段标题太长了（{title.Length} 字），最多 {MaxNextStepTitleLength} 字，没改成。",
                $"下一段标题太长了（{title.Length} 字），最多 {MaxNextStepTitleLength} 字（nextStepTitle）。"), null, null);
        }

        // P2-5a：省略 notes / minutes（null）→ 沿用旧下一段的值（和界面「换一段 / 拆小一点」的 keepMeta 一致）；
        // 显式给 "" / 0 才清空；给新值就用新值。before.NextStep 为 null（本来没下一段）时沿用即 null。
        var oldStep = before.NextStep;
        string? notes;
        if (action.NextStepNotes is null)
        {
            notes = oldStep?.Notes;
        }
        else
        {
            notes = NormalizeNotes(action.NextStepNotes, out var notesError);
            if (notesError is not null)
            {
                return (Fail(op, notesError, notesError), null, null);
            }
        }

        // 0 是「清空预计时长」的显式写法，不算非法值；负数 / 超过上限才拒绝。
        if (action.NextStepMinutes is { } givenMinutes && givenMinutes != 0
            && (givenMinutes < 1 || givenMinutes > MaxEstimateMinutes))
        {
            return (Fail(op, $"下一段的预计时长要在 1–{MaxEstimateMinutes} 分钟之间（这次是 {givenMinutes} 分钟），没改成。",
                $"nextStepMinutes 要在 1–{MaxEstimateMinutes} 之间（这次是 {givenMinutes}）；清空请显式传 0。"), null, null);
        }

        int? estimateMinutes = action.NextStepMinutes is null
            ? oldStep?.EstimateMinutes
            : action.NextStepMinutes == 0 ? null : action.NextStepMinutes;

        var nextStep = new GoalNextStep
        {
            Title = title,
            Notes = notes,
            EstimateMinutes = estimateMinutes
        };

        var after = await _goals.SetNextStepAsync(id, nextStep, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（SetNextStepAsync）。"), null, null);
        }

        var oldTitle = before.NextStep?.Title ?? string.Empty;
        var detail = oldTitle.Length == 0
            ? $"下一段已定：「{title}」"
            : string.Equals(oldTitle, title, StringComparison.Ordinal)
                ? $"下一段已更新：「{title}」"
                : $"下一段已换成「{title}」";

        if (before.NextStepItemId is not null && after.NextStepItemId is null)
        {
            detail += "；之前排好的那条日程还在，只是不再挂在这一段上";
        }

        return (Ok(op, after.Id, after.Name, detail), after, null);
    }

    // ---------- schedule_next_step ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        ScheduleGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要排哪个目标，没排成。",
                "没给要排哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没排成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (before.NextStep is null)
        {
            return (Fail(op, "这个目标还没定下一段，没排成；先定一段再排。",
                "这个目标还没定下一段；先用 set_goal_next_step 定一段，再排进日程。"), null, null);
        }

        if (before.Status != ProjectStatus.Active)
        {
            return (Fail(op, $"目标现在是「{before.Status.ToDisplayName()}」状态，没排成；先改回进行中再排。",
                $"目标现在是「{before.Status.ToDisplayName()}」状态（status={before.Status}）；先 update_goal 把 status 改回 active，再排下一段。"), null, null);
        }

        var dateRaw = action.Date?.Trim();
        if (string.IsNullOrEmpty(dateRaw))
        {
            return (Fail(op, "没给要排到哪一天，没排成。",
                "没给 date（排到哪一天，yyyy-MM-dd）。"), null, null);
        }

        var day = ParseDate(dateRaw);
        if (day is null)
        {
            return (Fail(op, "日期没看懂，没排成。",
                $"日期「{dateRaw}」看不懂，要写成 yyyy-MM-dd（date）。"), null, null);
        }

        var onDay = day.Value;

        TimeSpan? time = null;
        var timeRaw = action.Time?.Trim();
        if (!string.IsNullOrEmpty(timeRaw))
        {
            time = ParseTime(timeRaw);
            if (time is null)
            {
                return (Fail(op, "时间没看懂，没排成。",
                    $"时间「{timeRaw}」看不懂，要写成 HH:mm（time）。"), null, null);
            }
        }

        // 排之前先拍旧日程：如果这次是改期原来那条，撤销要把旧日期 / 旧标题还回去。
        Item? oldItem = null;
        if (before.NextStepItemId is { } oldItemId)
        {
            oldItem = await _items.GetByIdAsync(oldItemId, ct);
        }

        var itemId = await _goals.ScheduleNextStepAsync(id, onDay, time, ct);
        if (itemId is null)
        {
            return (Fail(op, "没排成：目标可能刚被删了，或者下一段已经被清掉。",
                $"没排成：目标（{id}）可能刚被删了，或下一段已被清掉（ScheduleNextStepAsync 返回 null）。"), null, null);
        }

        var after = await _goals.GetByIdAsync(id, ct);
        var afterItem = await _items.GetByIdAsync(itemId.Value, ct);
        if (after is null || afterItem is null)
        {
            return (Fail(op, "排程没有完整保存下来，没排成；可以让我先核对一下再试。",
                "排程没有完整落库（目标或日程找不到），请先 query_goals / query_items 核对再重试。"), null, null);
        }

        // 同批记 item 的改动：新建 → Create（before=null）；改期旧日程 → Update（before/after 快照）。
        List<ActionLogRepository.ActionEntry>? extra = null;
        var itemAfterJson = JsonSerializer.Serialize(ItemSnapshot.From(afterItem));
        var rescheduled = oldItem is not null && oldItem.Id == afterItem.Id;
        if (rescheduled)
        {
            var itemBeforeJson = JsonSerializer.Serialize(ItemSnapshot.From(oldItem!));
            if (!string.Equals(itemBeforeJson, itemAfterJson, StringComparison.Ordinal))
            {
                extra = new List<ActionLogRepository.ActionEntry>
                {
                    new(ActionType.Update, afterItem.Id, itemBeforeJson, itemAfterJson, "items")
                };
            }
        }
        else
        {
            extra = new List<ActionLogRepository.ActionEntry>
            {
                new(ActionType.Create, afterItem.Id, null, itemAfterJson, "items")
            };
        }

        var when = time is null
            ? $"{DayText(onDay, DateOnly.FromDateTime(DateTime.Now))}（全天）"
            : $"{DayText(onDay, DateOnly.FromDateTime(DateTime.Now))} {time.Value.ToString(@"hh\:mm")}";
        var detail = $"已把下一段排到 {when}：{before.NextStep.Title}（目标：{after.Name}"
                     + (rescheduled ? "；原来的日程已改期" : string.Empty) + "）";

        // 返回的 Id 是那条日程的 id（模型接下来想改它、或用户点开它，都靠这个 id）。
        return (Ok(op, afterItem.Id, before.NextStep.Title, detail), after, extra);
    }

    // ---------- complete_next_step ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        CompleteGoalNextStepAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说是哪个目标做完了，没改成。",
                "没给哪个目标做完了（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没改成。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        if (before.NextStep is null)
        {
            return (Fail(op, "这个目标还没有下一段，没法标记完成。",
                "这个目标还没有下一段（nextStep 为空），没法标记完成；先 set_goal_next_step 定一段。"), null, null);
        }

        // 先拍挂着的那条日程（如有）：它若被自动勾完成，撤销时要把「未完成」还回去。
        var linkedItemId = before.NextStepItemId;
        Item? oldItem = linkedItemId is { } lid ? await _items.GetByIdAsync(lid, ct) : null;

        var after = await _goals.CompleteNextStepAsync(id, ct);
        if (after is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没改成。",
                $"找不到这个目标（{id}），可能刚被删了（CompleteNextStepAsync）。"), null, null);
        }

        var itemToggled = false;
        List<ActionLogRepository.ActionEntry>? extra = null;

        if (linkedItemId is { } itemId
            && oldItem is not null
            && oldItem.Status is ItemStatus.Pending or ItemStatus.InProgress)
        {
            var afterItem = await _items.GetByIdAsync(itemId, ct);
            if (afterItem is not null && afterItem.Status == ItemStatus.Done)
            {
                itemToggled = true;
                extra = new List<ActionLogRepository.ActionEntry>
                {
                    new(ActionType.Update, afterItem.Id,
                        JsonSerializer.Serialize(ItemSnapshot.From(oldItem)),
                        JsonSerializer.Serialize(ItemSnapshot.From(afterItem)), "items")
                };
            }
        }

        var detail = $"下一段已完成，已记入已走过：{before.NextStep.Title}"
                     + (itemToggled ? "（挂着的日程也勾完成了）" : string.Empty);
        return (Ok(op, after.Id, after.Name, detail), after, extra);
    }

    // ---------- delete_goal（高影响） ----------

    private async Task<(ActionOutcome Outcome, Goal? After, List<ActionLogRepository.ActionEntry>? ExtraEntries)>
        DeleteGoalAsync(AiAction action, string op, Goal? before, CancellationToken ct)
    {
        if (action.Id is not { } id)
        {
            return (Fail(op, "没说要删哪个目标，没删。",
                "没给要删哪个目标（id）。"), null, null);
        }

        if (before is null)
        {
            return (Fail(op, "找不到这个目标，可能已经被删了，没删。",
                $"找不到这个目标（{id}），可能已经被删了。"), null, null);
        }

        // 纵深防御：AgentService 的高影响门（权限开 + 上一轮问过 + 用户明确同意 + confirmed=true）
        // 应在到达这里之前就拦掉。但删目标这事不能只靠一道门——Confirmed 不是 true 就绝不删。
        // Detail 保持用户可读；「问用户 / confirmed=true」这种内部指令只放 ModelDetail（P1-4）。
        if (action.Confirmed != true)
        {
            return (Fail(op, "还没删——删除目标要先确认：真的要删掉这个目标吗？",
                "delete_goal 是高影响操作：必须先问过用户，等用户明确同意后才带 confirmed=true 再发；这一轮不要删。"),
                null, null);
        }

        var deleted = await _goals.DeleteAsync(id, ct);
        if (deleted is null)
        {
            return (Fail(op, "找不到这个目标，可能刚被删了，没删。",
                $"找不到这个目标（{id}），可能刚被删了（DeleteAsync）。"), null, null);
        }

        // 只删目标：挂着的日程不删、也不清 ProjectId（它们仍是那天的普通日程）。
        var detail = $"已删除目标「{before.Name}」（只删目标，已排的日程都留着；可撤销）";
        return (Ok(op, deleted.Id, before.Name, detail), deleted, null);
    }

    // ==================================================================
    // 读：query_goals 的文本格式（AgentService 的 RunQueryGoalsAsync 调用）
    // ==================================================================

    /// <summary>
    /// 给 AgentService 的 RunQueryGoalsAsync 用：按一条 query_goals 动作查目标，返回回喂给模型的文本。
    ///
    /// 支持：id（单个详情，忽略 keyword/status）、keyword（名称 / 为什么 / 路标 / 已走过 / 下一段模糊）、
    /// status（active / paused / achieved / all，默认 all）。最多列 20 个；空则明说没有。
    /// 会把「下一段排到哪条日程的什么时候」也写进去（为此会按 NextStepItemId 去取那条日程）。
    /// </summary>
    public async Task<string> QueryForModelAsync(AiAction query, DateOnly today, CancellationToken ct = default)
    {
        var all = await _goals.GetAllAsync(ct);

        if (query.Id is { } id)
        {
            var one = all.FirstOrDefault(g => g.Id == id);
            if (one is null)
            {
                return $"没有找到这个目标（id={id}）；可能已被删除。可以先用 query_goals（不带 id）列出全部目标。";
            }

            return await FormatForModelAsync(one, today, ct);
        }

        var notes = new List<string>();
        var matched = all;

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var raw = query.Status.Trim();
            if (TryParseQueryStatus(raw, out var wanted))
            {
                if (wanted is not null)
                {
                    matched = matched.Where(g => g.Status == wanted.Value).ToList();
                }
            }
            else
            {
                notes.Add($"- status「{raw}」不认识，没有按状态筛（可用：active / paused / achieved / all）。");
            }
        }

        var keyword = query.Keyword?.Trim() ?? string.Empty;
        if (keyword.Length > 0)
        {
            matched = matched.Where(g => Matches(g, keyword)).ToList();
        }

        var lines = new List<string>(notes);
        var head = keyword.Length > 0 ? $"关键词「{keyword}」的目标" : "目标";

        if (matched.Count == 0)
        {
            lines.Add($"{head}：没有符合条件的。");
            if (all.Count == 0)
            {
                lines.Add("现在还没有任何目标（一个目标都没有）。");
            }

            return string.Join("\n", lines);
        }

        lines.Add($"{head}，共 {matched.Count} 个：");
        foreach (var g in matched.Take(MaxQueryRows))
        {
            Item? item = null;
            if (g.NextStepItemId is { } itemId)
            {
                item = await _items.GetByIdAsync(itemId, ct);
            }

            lines.Add(BuildLine(g, today, item));
        }

        if (matched.Count > MaxQueryRows)
        {
            lines.Add($"（还有 {matched.Count - MaxQueryRows} 个没列出；可以加 keyword 或 status 缩小范围。）");
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// 单个目标的文本（不查日程：「已排」只能显示成「已排进日程」，没有具体日期）。
    /// 要带「已排到 12-22 09:00」的完整版用 <see cref="FormatForModelAsync"/> 或
    /// <see cref="QueryForModelAsync"/>。
    /// </summary>
    public static string FormatForModel(Goal goal, DateOnly today) => FormatForModel(goal, today, null);

    /// <summary>单个目标的文本，带上下一步挂着的那条日程（可为 null）。</summary>
    public static string FormatForModel(Goal goal, DateOnly today, Item? scheduledItem) =>
        BuildLine(goal, today, scheduledItem);

    /// <summary>单个目标的完整文本：会按 NextStepItemId 取那条日程，把「已排到哪天几点」写出来。</summary>
    public async Task<string> FormatForModelAsync(Goal goal, DateOnly today, CancellationToken ct = default)
    {
        Item? item = null;
        if (goal.NextStepItemId is { } itemId)
        {
            item = await _items.GetByIdAsync(itemId, ct);
        }

        return BuildLine(goal, today, item);
    }

    /// <summary>
    /// 一条目标给模型的精简行。格式（和 ItemTools 的 FormatItemLine 同一风格，一行一个目标）：
    /// <code>
    /// - id=&lt;guid&gt; | 开题报告 | 进行中 | 截止 12-25 18:00 | 为什么：把选题定下来 | 你在这：第 2/4 站 | 路标: 1. [id=&lt;路标 id&gt;] 定题 ✓ | 2. [id=&lt;路标 id&gt;] 查文献 ○ | 3. [id=&lt;路标 id&gt;] 写提纲 ○ | 已走过: ✓ 定题（12-18） | ✓ 读完 3 篇文献（12-19） | 下一段: 写提纲初稿（约 25 分钟；已排到 12-22 09:00）；说明：只写三级标题
    /// </code>
    /// 路标两处规矩（P1-A / N-1）：
    ///   1. 每一站都带 original id：`序号. [id=&lt;guid&gt;] 标题 ○/✓`，已完成 / 未完成都带。
    ///      模型回传 set_goal_milestones 时带这个 id + 原 title，仓储才能按 id 保留 Done / DoneAt，
    ///      不把已完成路标当成「被移出地图」再记一遍已走过。
    ///   2. 路标标题不截断（最长 MaxMilestoneTitleLength=100 字原样输出）：模型照抄回来才不会被截短。
    /// 目标名 / 为什么 / 下一段 / 说明 / 已走过 仍按原长度截断（它们不需要回传）。
    /// 没有路标的老目标：`路标: 无`，不写「你在这」。
    /// </summary>
    private static string BuildLine(Goal goal, DateOnly today, Item? scheduledItem)
    {
        var parts = new List<string>
        {
            $"id={goal.Id}",
            Short(goal.Name, 80),
            goal.Status.ToDisplayName()
        };

        parts.Add(goal.Deadline is { } deadline
            ? "截止 " + DeadlineText(deadline, today)
            : "截止 未定");

        if (!string.IsNullOrWhiteSpace(goal.Why))
        {
            parts.Add("为什么：" + Short(goal.Why, 100));
        }

        if (goal.TotalMilestones > 0)
        {
            parts.Add($"你在这：第 {goal.CurrentStop}/{goal.TotalMilestones} 站");
            var marks = goal.Milestones.Select((m, i) =>
                $"{i + 1}. [id={m.Id}] {m.Title} {(m.Done ? "✓" : "○")}");
            parts.Add("路标: " + string.Join(" | ", marks));
        }
        else
        {
            // 旧 9 个项目 / 还没拆的目标：不要编一个假进度出来。
            parts.Add("路标: 无");
        }

        // 已走过 = 已点亮的路标（按路标顺序） + Walked 里记下的已完成段 / 被移走的旧路标。
        var walked = new List<string>();
        foreach (var m in goal.Milestones.Where(m => m.Done))
        {
            walked.Add("✓ " + WalkedText(m.Title, m.DoneAt, today));
        }

        foreach (var w in goal.Walked)
        {
            walked.Add("✓ " + WalkedText(w.Title, w.DoneAt, today));
        }

        if (walked.Count > 0)
        {
            var shown = string.Join(" | ", walked.Take(MaxWalkedInLine));
            if (walked.Count > MaxWalkedInLine)
            {
                shown += $" | …等 {walked.Count} 条";
            }

            parts.Add("已走过: " + shown);
        }

        if (goal.NextStep is { } next)
        {
            var meta = new List<string>();
            if (next.EstimateMinutes is > 0)
            {
                meta.Add($"约 {next.EstimateMinutes} 分钟");
            }

            meta.Add(ScheduledText(goal, scheduledItem));

            var line = $"下一段: {Short(next.Title, 80)}（{string.Join("；", meta)}）";
            if (!string.IsNullOrWhiteSpace(next.Notes))
            {
                line += "；说明：" + Short(next.Notes, 100);
            }

            parts.Add(line);
        }
        else
        {
            parts.Add("下一段: 无");
        }

        return "- " + string.Join(" | ", parts);
    }

    // ==================================================================
    // 给 lead 的接线小工具：AI 勾完成日程 → 自动记入已走过，并进同一个撤销批次
    // ==================================================================

    /// <summary>
    /// 当 AI 的 set_status / update_item 把某条「挂着下一段」的日程勾完成时调用：
    /// 走 <see cref="GoalRepository.OnItemCompletedAsync"/> 自动把下一段记入已走过，
    /// 并把目标的前后快照写进 ActionLog（TargetType="goals"）。
    ///
    /// 【怎么接】AgentService 在 ItemTools.ExecuteAsync 拿到 writeBatch 之后，对每个
    /// 「成功且把 item 改成 Done」的动作调用本方法，把 writeBatch 当 batchId 传进来：
    /// 这样 item 的改动和目标侧的自动完成共用一个撤销批次，undo_last 一次全撤。
    /// 没有命中目标时返回传入的 batchId（或 null），不写空日志。
    /// </summary>
    public async Task<Guid?> LogNextStepAutoCompletedAsync(
        Guid itemId,
        string? summary = null,
        CancellationToken ct = default,
        Guid? batchId = null)
    {
        var changed = await _goals.OnItemCompletedAsync(itemId, ct);
        if (changed.Count == 0)
        {
            return batchId;
        }

        var entries = changed.Select(x => new ActionLogRepository.ActionEntry(
            ActionType.Update,
            x.After.Id,
            JsonSerializer.Serialize(GoalSnapshot.From(x.Before)),
            JsonSerializer.Serialize(GoalSnapshot.From(x.After)),
            "goals")).ToList();

        return await _logs.LogBatchAsync(
            ActionActor.Ai, entries, summary ?? "完成日程，自动记入已走过", ct, batchId);
    }

    // ==================================================================
    // 文本小工具
    // ==================================================================

    private static string Short(string? text, int max)
    {
        var one = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

    private static string DayText(DateOnly day, DateOnly today) =>
        day.Year == today.Year ? $"{day:MM-dd}" : $"{day:yyyy-MM-dd}";

    private static string DateText(DateTimeOffset at, DateOnly today)
    {
        var local = at.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        return DayText(day, today);
    }

    /// <summary>
    /// 截止时间的显示口径：有具体时刻 → 「12-25 18:00」；没有（当天 23:59:59.999）→ 「12-25」；
    /// 已经过了 → 后面加「（已过）」。只陈述事实，不标红、不催。
    /// </summary>
    private static string DeadlineText(DateTimeOffset deadline, DateOnly today)
    {
        var local = deadline.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        var text = DayText(day, today);
        if (local.TimeOfDay != EndOfDayTime)
        {
            text += " " + local.ToString("HH:mm");
        }

        if (day < today)
        {
            text += "（已过）";
        }

        return text;
    }

    /// <summary>「23:59:59.999」是「没有具体时刻」的哨兵（见 DateHelper.EndOfDay）。</summary>
    /// <remarks>四参 TimeSpan 是（天, 时, 分, 秒）——不是（时, 分, 秒, 毫秒）；毫秒要写五参，别写错。</remarks>
    private static readonly TimeSpan EndOfDayTime = new(0, 23, 59, 59, 999);

    private static string WalkedText(string title, DateTimeOffset? doneAt, DateOnly today) =>
        doneAt is { } d
            ? $"{Short(title, 40)}（{DateText(d, today)}）"
            : Short(title, 40);

    /// <summary>下一段排到哪了。未排 / 已排但日程找不到 / 已排到具体时刻（附日程状态）。</summary>
    private static string ScheduledText(Goal goal, Item? scheduledItem)
    {
        if (goal.NextStepItemId is null)
        {
            return "未排";
        }

        if (scheduledItem is null)
        {
            return "已排进日程（那条日程没找到，可能已被删）";
        }

        var when = ItemWhenText(scheduledItem);
        var state = scheduledItem.Status switch
        {
            ItemStatus.Done => "（已完成）",
            ItemStatus.Abandoned => "（已放弃）",
            ItemStatus.Skipped => "（已跳过）",
            _ => string.Empty
        };

        return $"已排到 {when}{state}";
    }

    /// <summary>一条日程什么时候：有 StartAt 用 StartAt；只有 DueAt 且不是 23:59 的也算有具体时刻。</summary>
    private static string ItemWhenText(Item item)
    {
        var at = item.StartAt ?? item.DueAt;
        if (at is null)
        {
            return "（没日期）";
        }

        var local = at.Value.ToLocalTime();
        var day = DateOnly.FromDateTime(local.DateTime);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var text = DayText(day, today);
        if (item.StartAt is not null || local.TimeOfDay != EndOfDayTime)
        {
            text += " " + local.ToString("HH:mm");
        }

        return text;
    }

    // ==================================================================
    // 参数解析 / 校验小工具
    // ==================================================================

    private static bool IsNone(string text) =>
        text.Equals("none", StringComparison.OrdinalIgnoreCase)
        || text.Equals("null", StringComparison.OrdinalIgnoreCase)
        || text.Equals("无", StringComparison.Ordinal);

    private static string? NormalizeNotes(string? notes, out string? error)
    {
        error = null;
        if (notes is null)
        {
            return null;
        }

        var clean = notes.Trim();
        if (clean.Length == 0)
        {
            return null;
        }

        if (clean.Length > MaxNextStepNotesLength)
        {
            error = $"下一段说明太长了（{clean.Length} 字），最多 {MaxNextStepNotesLength} 字。";
            return null;
        }

        return clean;
    }

    /// <summary>目标状态的入参：active（进行中）/ paused（先放下）/ achieved（已达成）。</summary>
    private static bool TryParseGoalStatus(string? text, out ProjectStatus status)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "active":
            case "进行中":
                status = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
            case "搁置":
                status = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "completed":
            case "已达成":
                status = ProjectStatus.Achieved;
                return true;

            default:
                status = ProjectStatus.Active;
                return false;
        }
    }

    /// <summary>query_goals 的 status 过滤：active / paused / achieved / all（all → 返回 true 且 wanted=null）。</summary>
    private static bool TryParseQueryStatus(string text, out ProjectStatus? wanted)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "all":
            case "全部":
                wanted = null;
                return true;

            case "active":
            case "进行中":
                wanted = ProjectStatus.Active;
                return true;

            case "paused":
            case "archived":
            case "先放下":
                wanted = ProjectStatus.Archived;
                return true;

            case "achieved":
            case "done":
            case "已达成":
                wanted = ProjectStatus.Achieved;
                return true;

            default:
                wanted = null;
                return false;
        }
    }

    private static bool Matches(Goal goal, string keyword)
    {
        static bool Has(string? text, string k) =>
            !string.IsNullOrEmpty(text) && text.Contains(k, StringComparison.OrdinalIgnoreCase);

        if (Has(goal.Name, keyword) || Has(goal.Why, keyword))
        {
            return true;
        }

        if (goal.Milestones.Any(m => Has(m.Title, keyword)))
        {
            return true;
        }

        if (goal.Walked.Any(w => Has(w.Title, keyword)))
        {
            return true;
        }

        if (goal.NextStep is { } next && (Has(next.Title, keyword) || Has(next.Notes, keyword)))
        {
            return true;
        }

        return false;
    }

    // ---- 日期 / 时刻：和 ItemTools.Utils 同一套认法（复制，不动 ItemTools） ----

    private static DateOnly? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // 明确指定格式，避免把 "2026/10/27" 和 "10-27-2026" 混着解析出不同结果。
        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var d)
            ? d
            : null;
    }

    private static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var raw = text.Trim();

        if (TimeSpan.TryParseExact(raw, new[] { "HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss" },
                CultureInfo.InvariantCulture, out var exact))
        {
            return exact >= TimeSpan.Zero && exact < TimeSpan.FromDays(1) ? exact : null;
        }

        if (TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var loose))
        {
            if (loose >= TimeSpan.Zero && loose < TimeSpan.FromDays(1))
            {
                return loose;
            }
        }

        // 最后试中文口语："下午三点" "晚上十点半" "3点15"。
        return ParseSpokenTime(raw);
    }

    private static TimeSpan? ParseSpokenTime(string text)
    {
        var hourMatch = Regex.Match(text, @"(\d{1,2}|[一二三四五六七八九十两]+)\s*[点时]");
        if (!hourMatch.Success)
        {
            return null;
        }

        var hourText = hourMatch.Groups[1].Value;
        var hour = int.TryParse(hourText, out var n) ? n : SpokenNumber(hourText);
        if (hour is < 0 or > 23)
        {
            return null;
        }

        var tail = text[(hourMatch.Index + hourMatch.Length)..];
        var minute = 0;

        if (tail.Contains('半'))
        {
            minute = 30;
        }
        else if (tail.Contains("一刻"))
        {
            minute = 15;
        }
        else
        {
            var minuteMatch = Regex.Match(tail, @"(\d{1,2})\s*分");
            if (minuteMatch.Success)
            {
                minute = int.Parse(minuteMatch.Groups[1].Value);
            }
        }

        foreach (var (word, shift) in MeridiemWords)
        {
            if (shift > 0 && hour < 12 && text.Contains(word))
            {
                hour += shift;
                break;
            }
        }

        return hour > 23 || minute > 59 ? null : new TimeSpan(hour, minute, 0);
    }

    private static readonly (string Word, int Shift)[] MeridiemWords =
    {
        ("下午", 12), ("傍晚", 12), ("晚上", 12), ("夜里", 12), ("半夜", 0),
        ("中午", 0), ("上午", 0), ("早上", 0), ("凌晨", 0)
    };

    private static int SpokenNumber(string text) => text switch
    {
        "一" => 1, "两" => 2, "二" => 2, "三" => 3, "四" => 4, "五" => 5,
        "六" => 6, "七" => 7, "八" => 8, "九" => 9, "十" => 10,
        "十一" => 11, "十二" => 12,
        _ => -1
    };

    // ---- 截止时间的本地口径（和 DateHelper.StartOfDay / EndOfDay 同一算法） ----
    // DateHelper 是 Data 项目的 internal，Api 引不到；这里照同一算法写一份。
    // 目标是「无具体时刻 = 本地当天 23:59:59.999」，必须和 Item 截止日 / 日历对 DDL 的判定一致。

    private static DateTimeOffset StartOfDay(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static DateTimeOffset EndOfDay(DateOnly day) => StartOfDay(day).AddDays(1).AddMilliseconds(-1);

    // ---- 结果拼装 ----

    private static ActionOutcome Ok(string op, Guid id, string title, string detail) => new()
    {
        Op = op, Ok = true, Id = id, Title = title, Detail = detail
    };

    /// <summary>
    /// 失败结果：Detail = 给用户看的短句；modelDetail = 给模型的原文（必填，P1-F）。
    /// 模型侧读 ModelDetail ?? Detail，所以每条失败都必须把工具名 / 参数格式 / 重试指引放进 modelDetail，
    /// 不能只写用户话，也不能把内部话留在 Detail 里。
    /// </summary>
    private static ActionOutcome Fail(string op, string userText, string modelDetail)
    {
        if (string.IsNullOrWhiteSpace(userText) || string.IsNullOrWhiteSpace(modelDetail))
        {
            throw new ArgumentException("GoalTools.Fail 必须同时带用户可读短句和模型原文（P1-F）");
        }

        return new ActionOutcome
        {
            Op = op, Ok = false, Detail = userText, ModelDetail = modelDetail
        };
    }

    /// <summary>
    /// 工具名 → 撤销日志里的动作类型。
    /// create_goal → Create（撤销 = 软删）；delete_goal → SoftDelete（撤销 = 清墓碑）；
    /// 其余（update_goal / set_* / schedule / complete）→ Update（写回 before 快照）。
    /// </summary>
    private static ActionType ToActionType(string? op) => op?.Trim().ToLowerInvariant() switch
    {
        "create_goal" => ActionType.Create,
        "delete_goal" => ActionType.SoftDelete,
        _ => ActionType.Update
    };
}
