namespace DayManager.Core.Planning;

/// <summary>
/// 把「嘴上说做了、实际没做」的句子拦下来。
///
/// 【为什么这条规则不能只写在提示词里】
/// 提示词里早就写着「reply 必须和你实际做的 actions 完全一致」，
/// 模型还是会说「已经帮你勾了」——实测过，再加十遍也没用。
/// 长上下文里它会漏；而漏一次的代价是用户回头看见清单还挂着，
/// 从此不再信它说的任何一句「已经」。
///
/// 【两类空话，分开拦】
/// 1. **做了**：「已经帮你勾了 / 记下了 / 排好了」——本轮必须真有成功的工具调用；
/// 2. **会做**：「我会提醒你 / 我盯着钟 / 到点叫你」——本轮必须真落了一条 promise。
///    这一类比第一类更隐蔽：它编的不是数据，是**自己的能力**，而且没人能对账。
///
/// 【为什么是删句，不是改口】
/// 改写成「其实没做成」需要模型重写，那是又一次调用、又一次出错的机会。
/// 删掉越界的那一句，剩下的通常已经是完整答复；
/// 整句都被删空时由调用方补一句诚实的（见 AgentService）。
///
/// 【为什么放在 Core】
/// 冒烟测试要能直接调它。这种「删错了用户立刻看得见」的文本处理，
/// 不能只在真实对话里碰运气验证。
/// </summary>
public static class ReplyGuard
{
    /// <summary>「这件事我已经做了」的说法。判据要够具体，否则会误删正常的夸他。</summary>
    private static readonly string[] ActionClaims =
    {
        "帮你", "已经帮你", "已经记", "记下了", "已经设", "设好了",
        "已经排", "排好了", "已经加", "加上了", "已经改", "改好了",
        "已经勾", "勾上了", "勾好了", "已经建", "已经新建", "已经删",
        "已经放", "放好了", "记好了", "已经安排"
    };

    /// <summary>「我这就替你盯着」的说法。只有本轮真落了 promise 才允许说。</summary>
    private static readonly string[] MechanismClaims =
    {
        "提醒你", "叫你", "喊你", "盯着你", "盯着钟", "守着钟",
        "到点叫你", "到点喊你", "到点提醒你", "到点跟你说",
        "我会提醒", "我会叫", "我会喊", "我记着这事"
    };

    /// <summary>句子里带这些词，说明它说的是「做不到」，不是空话——留着。</summary>
    private static readonly string[] Negations =
    {
        "不了", "不能", "没法", "做不到", "没帮你", "不帮你", "帮不了", "忘记"
    };

    /// <summary>一次校验的结果。删了几句、是哪一类，调用方要能记日志。</summary>
    public sealed record Result(
        string Reply,
        int RemovedCount,
        bool RemovedActionClaim,
        bool RemovedMechanismClaim);

    /// <summary>
    /// 校验并删掉越界的句子。
    /// </summary>
    /// <param name="reply">已经过 <see cref="ReplyCleaner"/> 的回复。</param>
    /// <param name="hasSuccessfulAction">本轮是否真有成功的工具调用（含 promise）。</param>
    /// <param name="hasPromise">本轮是否真落了一条委托。</param>
    public static Result Apply(string? reply, bool hasSuccessfulAction, bool hasPromise)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return new Result(string.Empty, 0, false, false);
        }

        var removed = 0;
        var removedAction = false;
        var removedMechanism = false;
        var kept = new List<string>();

        foreach (var sentence in SplitSentences(reply))
        {
            // 它自己已经说了「做不到」的，不算空话。
            var denied = Negations.Any(n => sentence.Contains(n, StringComparison.Ordinal));

            if (!denied && !hasSuccessfulAction && ContainsAny(sentence, ActionClaims))
            {
                removed++;
                removedAction = true;
                continue;
            }

            if (!denied && !hasPromise && ContainsAny(sentence, MechanismClaims))
            {
                removed++;
                removedMechanism = true;
                continue;
            }

            kept.Add(sentence);
        }

        return new Result(string.Concat(kept), removed, removedAction, removedMechanism);
    }

    /// <summary>按句切开，标点留在原句里（和 <see cref="ReplyCleaner"/> 同一套切法）。</summary>
    public static IEnumerable<string> SplitSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var lines = text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var line in lines)
        {
            foreach (var sentence in System.Text.RegularExpressions.Regex.Split(line, "(?<=[。！？；.!?;])"))
            {
                var trimmed = sentence.Trim();
                if (trimmed.Length > 0)
                {
                    yield return trimmed;
                }
            }
        }
    }

    private static bool ContainsAny(string sentence, string[] words) =>
        words.Any(w => sentence.Contains(w, StringComparison.Ordinal));
}
