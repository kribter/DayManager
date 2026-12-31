using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data;
using Microsoft.EntityFrameworkCore;
using DayManager.Api.Modules.Chat;
using DayManager.Data.Common;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Schedule;

/// <summary>
/// 执行 AI 要求写的动作（朋友核心第一刀后的工具集）。
///
/// 【这一层是"AI 能管所有内容"真正落地的地方】
/// 模型只能输出文字，它说"把这三件事推到明天"并不会真的改变任何数据。
/// 中间必须有人把它翻译成数据库操作——也就是这里。
///
/// 只接写工具：create_item / update_item / set_status / delete_item。
/// 读工具（query_items / recall_memory）、undo_last、save_memory / delete_memory、
/// 以及高影响操作的权限门都由 AgentService 处理，不会传到这一层。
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
public sealed partial class ItemTools : IToolHandler
{
    public string ModuleName => "schedule";

    public bool CanHandle(string op) => op?.Trim().ToLowerInvariant() is
        "create_item" or "update_item" or "set_status" or "delete_item";
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ItemRepository _items;
    private readonly ActionLogRepository _logs;

    /// <summary>日界（0–6）：AI 建日程 / 改期时"今天"必须和界面同一个答案。</summary>
    private readonly PolicyRepository _policy;

    public ItemTools(
        IDbContextFactory<AppDbContext> dbFactory,
        ItemRepository items,
        ActionLogRepository logs,
        PolicyRepository policy)
    {
        _dbFactory = dbFactory;
        _items = items;
        _logs = logs;
        _policy = policy;
    }

    /// <summary>
    /// 执行一批动作。返回执行结果和批次号（没有实际改动时为 null）。
    /// <paramref name="batchId"/>（2026-12-20 第二刀）：同一轮还有目标写动作时，由 AgentService
    /// 传一个共享批次号进来，让 item + goal 共用同一个撤销批次（undo_last 一次全撤）。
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

        if (entries.Count == 0)
        {
            // 【2026-12-22 P2-5b】一条实际写入都没有 → 不产生批次号，也不把调用方传进来的 batchId
            // （混批时 AgentService 预生成的 sharedBatch）原样回传：库里 0 条日志却返回非空 BatchId，
            // 会让气泡出现「撤回」按钮、点下去什么也没得撤。只有真的落日志才返回批次号。
            return (outcomes, null);
        }

        // 传入的 batchId 非空 = 和同一轮的目标写动作共用一个撤销批次（见 AgentService）。
        var logged = await _logs.LogBatchAsync(ActionActor.Ai, entries, summary, ct, batchId);
        return (outcomes, logged);
    }

    private async Task<(ActionOutcome Outcome, Item? After)> ApplyOneAsync(AiAction action, CancellationToken ct)
    {
        var op = action.Op?.Trim().ToLowerInvariant() ?? string.Empty;

        switch (op)
        {
            case "create_item":
                return await CreateAsync(action, ct);

            case "update_item":
                return await UpdateAsync(action, ct);

            case "set_status":
                return await SetStatusAsync(action, ct);

            case "delete_item":
                return await DeleteAsync(action, ct);

            default:
                // 【为什么不猜一个接近的操作】
                // 模型输出了没定义的 op，最可能的原因是它没看懂工具说明，
                // 这时候替它猜一个，等于用一个错误去掩盖另一个错误。
                // 把可用操作列出来告诉它，下一轮它自己就对了。
                // 读工具 / undo_last / 记忆 / 删除类若漏到这里，也走这条：这一层只接四个写工具。
                var unknown = string.IsNullOrEmpty(op) ? "(空)" : action.Op!.Trim();
                return (Fail(unknown,
                    "不认识这个操作。可用的只有：create_item / update_item / set_status / delete_item。"), null);
        }
    }
}
