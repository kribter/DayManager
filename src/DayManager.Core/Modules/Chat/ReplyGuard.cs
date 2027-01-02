namespace DayManager.Core.Modules.Chat;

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
        // 2026-12-20 第二刀：删掉宽泛的「帮你 / 已经帮你」——「要我帮你删吗？」「我帮你查了」
        // 都会被它们误删（评审 P1-5）。只保留「真做了才说」的完成词；「帮你 X 好了」单列。
        "已经记", "记下了", "已经设", "设好了",
        "已经排", "排好了", "已经加", "加上了", "已经改", "改好了",
        "已经勾", "勾上了", "勾好了", "已经建", "已经新建", "已经删",
        "已经放", "放好了", "记好了", "已经安排",
        "建好了", "创建了", "创建好了", "安排好了",
        "帮你办了", "帮你办好了", "帮你弄好了", "帮你搞定了", "帮你处理好了",
        "已帮你办妥", "帮你办妥", "办妥了", "已经办妥", "搞定啦", "已经搞定",
        "帮你改好了", "帮你记好了", "帮你排好了", "帮你做好了", "帮你写好了",
        "帮你收好了", "帮你整理好了",
        "已经帮你改成", "已经帮你设成", "已经帮你调成", "已经帮你排到", "已经帮你加到",
        "已经帮你记成", "已经帮你换成",
        "帮你改成了", "帮你设成了", "帮你调成了", "帮你排到了", "帮你加到了",
        "帮你记成了", "帮你换成了"
    };

    /// <summary>
    /// 「我替你查了 / 看了」类说法：只有本轮**读工具真的成功回喂过**才允许说
    /// （2026-12-20 第二刀）。读成功 → 放行「我帮你查了，今天两件事。」；
    /// 没读成功还说 → 当空话删掉。
    ///
    /// 【为什么和 ActionClaims 分开】
    /// 写成功不能给读空话背书（读工具没跑过却说「帮你查了」照样是编的），
    /// 读成功也不能给「已经帮你记下了」这类写空话背书。两组各看各的 has*。
    /// </summary>
    private static readonly string[] ReadClaims =
    {
        "帮你查了", "帮你查过了", "帮你查到了",
        "帮你看了", "帮你看过了",
        "帮你翻了", "帮你翻了一下",
        "帮你搜了", "帮你搜过了",
        "帮你找了一下", "帮你找过了"
    };

    /// <summary>
    /// 2026-12-19 补的「做成了」说法：删 / 清 / 撤。
    /// 旧的 ActionClaims 只认「已经删」，实测模型在删除被拒时回的是「删了，那条记忆没了」——
    /// 只说不含「已经」的「删了」，旧词表漏掉了。这一组只在非疑问句里生效
    /// （「确定删掉吗？」「要删了吗？」这种问句不能当空话删掉）。
    /// </summary>
    private static readonly string[] ExtraActionClaims =
    {
        "删了", "删掉了", "删好了", "删完了", "删没了", "删除了", "删除好了", "删除成功",
        "已经删除", "已经删掉", "已删", "已清", "清掉了", "清空了", "清好了",
        "这就删", "马上删", "正在删", "这就帮你", "马上帮你",
        "撤了", "撤销了", "已撤销", "已撤", "撤销成功"
    };

    /// <summary>「我这就替你盯着」的说法。只有本轮真有到点提醒机制才允许说（旧版是 promise；现在只有定时任务）。</summary>
    private static readonly string[] MechanismClaims =
    {
        "提醒你", "叫你", "喊你", "盯着你", "盯着钟", "守着钟",
        "到点叫你", "到点喊你", "到点提醒你", "到点跟你说",
        "我会提醒", "我会叫", "我会喊", "我记着这事"
    };

    /// <summary>句子里带这些词，说明它说的是「做不到」，不是空话——留着。</summary>
    private static readonly string[] Negations =
    {
        "不了", "不能", "没法", "做不到", "没帮你", "不帮你", "帮不了", "忘记",
        // 「别删了」「不要删」不是在说「已经删了」：否定词让 ExtraActionClaims 不生效。
        "别删", "不要删", "不删", "先别", "不用删", "先不删"
    };

    /// <summary>一次校验的结果。删了几句、是哪一类，调用方要能记日志。</summary>
    public sealed record Result(
        string Reply,
        int RemovedCount,
        bool RemovedActionClaim,
        bool RemovedMechanismClaim);

    /// <summary>
    /// 铁律 ⑤ 诚实兜底：当工具执行报错且模型幻觉宣称办妥时，构造直说失败原因的诚实回复。
    /// </summary>
    public static string BuildHonestFailureFallback(IReadOnlyList<string> failureDetails)
    {
        if (failureDetails is null || failureDetails.Count == 0)
        {
            return "刚才这步没执行成功，你可以点重试再试一次。";
        }

        var brief = string.Join("；", failureDetails.Where(s => !string.IsNullOrWhiteSpace(s)).Take(3));
        return $"刚才没有办成：{brief}。你可以点重试，或者换个说法再试一次。";
    }

    /// <summary>
    /// 校验并删掉越界的句子。
    /// </summary>
    /// <param name="reply">已经过 <see cref="ReplyCleaner"/> 的回复。</param>
    /// <param name="hasSuccessfulAction">本轮是否真有成功的写工具调用（含 promise）。</param>
    /// <param name="hasPromise">本轮是否真落了一条委托。</param>
    /// <param name="hasSuccessfulRead">
    /// 本轮是否真的成功跑过读工具并把结果回喂给模型（query_items / recall_memory）。
    /// 读成功才允许说「我帮你查了 / 看了」；默认 false，旧的三个参数调用不受影响。
    /// </param>
    public static Result Apply(string? reply, bool hasSuccessfulAction, bool hasPromise, bool hasSuccessfulRead = false)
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

            // 问句 / 商量句里的「删了」「删掉吗」「要我帮你删吗」不是「已经做了」的声明，不能误删。
            // 2026-12-20 第二刀：这个判断现在对**所有** claim 词生效（旧版只对 ExtraActionClaims
            // 生效，于是含「帮你」的问句「要我帮你删吗？」整句被删空）。
            var isQuestion = sentence.Contains('？') || sentence.Contains('?') || sentence.Contains('吗')
                             || sentence.Contains("要不要", StringComparison.Ordinal)
                             || sentence.Contains("是否", StringComparison.Ordinal)
                             || sentence.Contains("想不想", StringComparison.Ordinal)
                             || sentence.Contains("要我", StringComparison.Ordinal);

            var claimsAction = ContainsAny(sentence, ActionClaims) || ContainsAny(sentence, ExtraActionClaims);
            var claimsRead = ContainsAny(sentence, ReadClaims);

            // 读成功放行读类说法；没读成功还说就是空话。写、读各看各的成功标记。
            var unbackedAction = !isQuestion && claimsAction && !hasSuccessfulAction;
            var unbackedRead = !isQuestion && claimsRead && !hasSuccessfulRead;

            if (!denied && (unbackedAction || unbackedRead))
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
