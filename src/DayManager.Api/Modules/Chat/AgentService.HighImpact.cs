using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Chat;

public partial class AgentService
{
    // ==================== 高影响确认门（删除类） ====================

    /// <summary>
    /// 高影响删除门：逐个动作判定，返回「放行」与「拒绝的 outcome」。
    ///
    /// 判定顺序（与评审 §2.4 一致；2026-12-22 P1-D1 / P1-D2 收紧）：
    ///   0. 一进闸门：把「本轮之前已有且未过期的 pending」取成快照，然后整表清空（一次性、只对紧邻的
    ///      下一条 user 消息有效）；本轮新记的 pending 留给下一条 user 消息；
    ///   1. 权限没开 → PermissionOff；
    ///   2. 模型没带 confirmed=true → AskFirst（记 pending 给下一轮）；
    ///   3. 用户这一轮的话不算明确同意 → NotAgreed（否定不记；问句 / 含糊话记 pending 给下一轮）；
    ///   4. 快照里没有这个 id，且上一轮 assistant 的删除确认问句没有**点名**这个目标 → NotAsked
    ///      （视为 AskFirst；记 pending 给下一轮）；
    ///   5. 都过 → 放行。
    ///
    /// 目标名解析（P1-D1）：delete_item → 条目标题；delete_goal → 目标名；delete_memory → 记忆内容。
    /// 解析不到名字 → 只能靠 pending 快照，不能靠上一轮问句（安全侧）。
    ///
    /// 拒绝的 outcome：Detail = 用户可读的一句话（App 气泡显示）；ModelDetail = 给模型的原文。
    ///
    /// 【lead 接 goal（delete_goal）时改哪里】
    ///   - Helpers 的 IsHighImpactDelete 加 delete_goal；
    ///   - 本方法不用改：所有删除类都走同一套门和文案；
    ///   - 删除成功后的 pending 清理也不用改（按 outcome.Id 匹配）。
    /// </summary>
    private async Task<(List<AiAction> Allowed, List<ActionOutcome> Refused)> GateHighImpactAsync(
        IReadOnlyList<AiAction> actions,
        string currentUserText,
        string? previousDeleteQuestion,
        CancellationToken ct)
    {
        var allowed = new List<AiAction>();
        var refused = new List<ActionOutcome>();

        // 【2026-12-22 P1-D2】pending 只对「紧邻的下一条 user 消息」有效、且是一次性的：
        // 一进闸门就先把本轮之前已有且未过期的 pending 取成局部快照，然后整表取空。
        //   - 本轮判定只看快照（看不到更早残留的 / 本轮刚记的）；
        //   - 本轮新 Remember（AskFirst / NotAgreed / NotAsked）留给下一条 user 消息；
        //   - 用户否定也一样：快照作废（不恢复），本轮也不记新的；
        //   - 即使这轮模型没发删除动作（actions=[]）也要清——否则隔一轮说句「好」还能捡回旧 pending。
        var now = DateTimeOffset.UtcNow;
        var pendingSnapshot = TakeHighImpactAskedSnapshot(now);

        // 用户这轮明确否定（「不要删」「算了」「我没同意删除」）：本轮不记任何 pending。
        var userNegated = HighImpactConfirmGate.IsExplicitNegation(currentUserText);

        var highAllowed = await _policy.GetBoolAsync(PolicyKeys.AiHighImpactAllowed, false, ct);

        foreach (var a in actions)
        {
            if (!IsHighImpactDelete(a))
            {
                if (_registry.Find(OpOf(a)) is not { IsFromPlugin: true, Enabled: true, IsHighImpact: true })
                {
                    allowed.Add(a);
                    continue;
                }
            }

            if (!highAllowed)
            {
                refused.Add(Fail(a, HighImpactConfirmGate.PermissionOffUserText, HighImpactConfirmGate.PermissionOffDetail));
                continue;
            }

            if (a.Confirmed != true)
            {
                // 记 pending（用户没否定时）：下一轮他若说「好 / 确认」并带 confirmed=true，就认这次问过。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.AskFirstUserText, HighImpactConfirmGate.AskFirstDetail));
                continue;
            }

            if (!HighImpactConfirmGate.UserConfirmed(currentUserText))
            {
                // 否定 → 不记；问句 / 含糊话（「可以删吗？」「再想想」）→ 记 pending 给下一条 user 消息，
                // 下一轮用户明确同意还能接着确认，不用模型重问一遍。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.NotAgreedUserText, HighImpactConfirmGate.NotAgreedDetail));
                continue;
            }

            // 【P1-D1】上一轮 assistant 的删除确认问句必须点名这个目标，才算「上一轮问过」。
            // 问 A 发 B / 问 A 发 A+B → 只有问句里点名的那个放行；问句没提名字 → 都不算。
            var askedInPreviousTurn = false;
            if (previousDeleteQuestion is not null)
            {
                var targetName = await ResolveHighImpactTargetNameAsync(a, ct);
                if (targetName is not null)
                {
                    askedInPreviousTurn = HighImpactConfirmGate.MentionsTarget(
                        previousDeleteQuestion,
                        targetName,
                        IsDeleteMemory(a) ? MemoryTargetPrefixLength : 4);
                }
            }

            if (!IsHighImpactAsked(a.Id, now, pendingSnapshot) && !askedInPreviousTurn)
            {
                // 这一轮还没问过他：首轮一句「删了吧」、或者接着别的话题说「好」都落在这里。
                // 记 pending 给下一条 user 消息；这轮不删。
                if (!userNegated)
                {
                    RememberHighImpactAsked(a.Id, now);
                }

                refused.Add(Fail(a, HighImpactConfirmGate.NotAskedUserText, HighImpactConfirmGate.NotAskedDetail));
                continue;
            }

            allowed.Add(a);
        }

        return (allowed, refused);
    }

    /// <summary>记忆内容通常比事项标题长：点名核对时用前 6 字片段（事项 / 目标用前 4 字）。</summary>
    private const int MemoryTargetPrefixLength = 6;

    /// <summary>
    /// 【P1-D1】解析高影响删除目标的名字，用来核对上一轮 assistant 的删除确认问句有没有点名它。
    /// delete_item → 条目标题；delete_goal → 目标名；delete_memory → 记忆内容。
    /// 解析不到（没 id / 记录不存在 / 已删）→ null：只能靠 pending 快照，不能靠上一轮问句。
    /// </summary>
    private async Task<string?> ResolveHighImpactTargetNameAsync(AiAction a, CancellationToken ct)
    {
        if (a.Id is not { } id)
        {
            return null;
        }

        if (IsDeleteItem(a))
        {
            return (await _items.GetByIdAsync(id, ct))?.Title;
        }

        if (IsDeleteGoal(a))
        {
            return (await _goals.GetByIdAsync(id, ct))?.Name;
        }

        if (IsDeleteMemory(a))
        {
            var all = await _memories.GetAllAsync(ct);
            return all.FirstOrDefault(m => m.Id == id)?.Content;
        }

        return null;
    }

    // ---------- pending：这一轮问过、等用户确认的删除目标（按 id，10 分钟过期） ----------

    /// <summary>
    /// 【P1-D2】进闸门时把「本轮之前已有且未过期」的 pending 取成快照，并把整表取空（一次性）。
    /// 用 TryRemove 逐个取走：过期的、以及不会再被本轮用到的旧记录都一并清掉。
    /// </summary>
    private Dictionary<Guid, DateTimeOffset> TakeHighImpactAskedSnapshot(DateTimeOffset now)
    {
        var snapshot = new Dictionary<Guid, DateTimeOffset>();
        foreach (var key in _highImpactAsked.Keys)
        {
            if (_highImpactAsked.TryRemove(key, out var askedAt)
                && now - askedAt <= HighImpactConfirmGate.PendingTtl)
            {
                snapshot[key] = askedAt;
            }
        }

        return snapshot;
    }

    private void RememberHighImpactAsked(Guid? id, DateTimeOffset now)
    {
        if (id is not { } key)
        {
            return;
        }

        _highImpactAsked[key] = now;
        ForgetExpiredHighImpactAsked(now);
    }

    /// <summary>本轮能不能凭 pending 放行：只看进闸门时取的快照（P1-D2：一次性、紧邻下一条 user）。</summary>
    private static bool IsHighImpactAsked(Guid? id, DateTimeOffset now, IReadOnlyDictionary<Guid, DateTimeOffset> snapshot)
    {
        if (id is not { } key || !snapshot.TryGetValue(key, out var askedAt))
        {
            return false;
        }

        return now - askedAt <= HighImpactConfirmGate.PendingTtl;
    }

    private void ForgetHighImpactAsked(Guid? id)
    {
        if (id is { } key)
        {
            _highImpactAsked.TryRemove(key, out _);
        }
    }

    /// <summary>顺手清过期的（不另开定时器；每次记新 pending 时最多扫几条）。</summary>
    private void ForgetExpiredHighImpactAsked(DateTimeOffset now)
    {
        foreach (var pair in _highImpactAsked)
        {
            if (now - pair.Value > HighImpactConfirmGate.PendingTtl)
            {
                _highImpactAsked.TryRemove(pair.Key, out _);
            }
        }
    }

    private static ActionOutcome Fail(AiAction action, string detail, string? modelDetail = null) => new()
    {
        Op = action.Op ?? string.Empty,
        Ok = false,
        Detail = detail,
        ModelDetail = modelDetail,
        Id = action.Id,
        Title = action.Title
    };

    /// <summary>
    /// 把 outcome.Detail 变成可拼进兜底句的事实片段：去首尾空白、去掉句末标点，避免「。。」「；；」。
    /// 只用于 P2-4 的兜底 / undo_last 成功覆盖，不改 outcome.Detail 本身（界面气泡仍显示原句）。
    /// </summary>
    private static string OutcomeFact(string? detail) =>
        (detail ?? string.Empty).Trim().TrimEnd('。', '；', ';', '，', ',', '、', ' ', '\t', '\r', '\n');
}
