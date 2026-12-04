using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using DayManager.Data.Repositories;
using DayManager.Data.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace DayManager.Api.Services;

/// <summary>
/// 执行 AI 要求的动作。
///
/// 【这一层是"AI 能管所有内容"真正落地的地方】
/// 模型只能输出文字，它说"把这三件事推到明天"并不会真的改变任何数据。
/// 中间必须有人把它翻译成数据库操作——也就是这里。
///
/// 【三条不能让步的原则】
///   1. **每一步都要留下可撤销的痕迹**：执行前存 before、执行后存 after。
///      没有这个，决策 D4（永久可撤）就是一句空话。
///   2. **不猜**。模型给了不认识的 op、不存在的 id、解析不了的日期，
///      一律明确报错并把错误说回给它，绝不"看着差不多就执行"。
///      猜错一次对用户的伤害，远大于多问一轮。
///   3. **整批共用一个批次号**。AI 一次动作改了五条，撤销必须能一次撤回来，
///      而不是让用户一条条点。
/// </summary>
public sealed partial class ItemTools
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ItemRepository _items;
    private readonly ActionLogRepository _logs;
    private readonly ProjectRepository _projects;

    /// <summary>日界（0–6）：AI 建日程时"今天"必须和界面同一个答案。</summary>
    private readonly PolicyRepository _policy;

    public ItemTools(
        IDbContextFactory<AppDbContext> dbFactory,
        ItemRepository items,
        ActionLogRepository logs,
        ProjectRepository projects,
        PolicyRepository policy)
    {
        _dbFactory = dbFactory;
        _items = items;
        _logs = logs;
        _projects = projects;
        _policy = policy;
    }

    /// <summary>
    /// 执行一批动作。返回执行结果和批次号（没有实际改动时为 null）。
    /// </summary>
    public async Task<(List<ActionOutcome> Outcomes, Guid? BatchId)> ExecuteAsync(
        IReadOnlyList<AiAction> actions,
        string summary,
        CancellationToken ct = default)
    {
        var outcomes = new List<ActionOutcome>();
        var entries = new List<ActionLogRepository.ActionEntry>();

        foreach (var action in actions)
        {
            // 执行前：把目标现在的样子拍下来。
            // 新建的动作没有"之前"，beforeJson 留 null，撤销时意味着删掉它。
            var before = action.Id.HasValue ? await FindAsync(action.Id.Value, ct) : null;
            var beforeJson = before is null ? null : JsonSerializer.Serialize(ItemSnapshot.From(before));

            var (outcome, after) = await ApplyOneAsync(action, ct);

            if (after is not null && outcome.Ok)
            {
                var afterJson = JsonSerializer.Serialize(ItemSnapshot.From(after));
                entries.Add(new ActionLogRepository.ActionEntry(
                    ToActionType(action.Op), after.Id, beforeJson, afterJson));
            }

            outcomes.Add(outcome);
        }

        Guid? batchId = null;
        if (entries.Count > 0)
        {
            batchId = await _logs.LogBatchAsync(ActionActor.Ai, entries, summary, ct);
        }

        return (outcomes, batchId);
    }

    private async Task<(ActionOutcome Outcome, Item? After)> ApplyOneAsync(AiAction action, CancellationToken ct)
    {
        switch (action.Op?.Trim().ToLowerInvariant())
        {
            case "create":
                return await CreateAsync(action, ct);

            case "set_status":
                return await SetStatusAsync(action, ct);

            case "reschedule":
                return await RescheduleAsync(action, ct);

            case "rename":
                return await RenameAsync(action, ct);

            case "delete":
                return await DeleteAsync(action, ct);

            case "query":
                // 【为什么这里不查，而是明确报错】
                // query 是只读动作，由 AgentService 消化掉，根本不该传到这一层
                // （这一层每走一步都要记 before/after 快照、进撤销批次）。
                // 真漏到这里，说明上面过滤掉了但没滤干净——静默忽略会让排查的人
                // 以为"查过了其实没查"，所以给一句指着源头的报错。
                return (Fail("query", "query 是只读查询，应由 AgentService 处理，不走执行器。"), null);

            default:
                // 【为什么不猜一个接近的操作】
                // 模型输出了没定义的 op，最可能的原因是它没看懂工具说明，
                // 这时候替它猜一个，等于用一个错误去掩盖另一个错误。
                // 把可用操作列出来告诉它，下一轮它自己就对了。
                return (Fail(action.Op ?? "(空)",
                    $"不认识这个操作。可用的只有：create / set_status / reschedule / rename / delete。"), null);
        }
    }

}
