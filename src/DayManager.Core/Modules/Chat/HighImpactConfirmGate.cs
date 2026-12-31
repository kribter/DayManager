using System.Text.RegularExpressions;
using DayManager.Core.Entities;

namespace DayManager.Core.Modules.Chat;

/// <summary>
/// 「高影响操作」（删除任务 / 删除记忆）的确认闸门。
///
/// 【为什么要有它】
/// 2026-12-19 定稿的权限分级：读 + 日常写默认开；删除这类高影响操作默认关，
/// 用户到设置里打开之后，**每一次**删除仍要先问过用户。
/// 只靠提示词写「先问一句」拦不住模型——和规矩确认（RuleConfirmGate）同一个道理，
/// 所以服务端同样要验两件事：模型带了 confirmed=true，且用户这一轮的话确实是同意。
///
/// 【为什么要求「用户这轮的话」而不是信模型】
/// 模型说「他同意了」不算数：取最后一条 user 消息自己看一眼。
/// 认不出来宁可拒收、让模型先问一句，也不要替用户把东西删了。
///
/// 【为什么是「两轮」而不是看到「帮我删掉 X」就直接删】
/// 用户第一轮说「把 X 删了」= 提出要求；模型要先回一句确认（「确定要删掉 X 吗？」），
/// 用户第二轮明确说「确认 / 删吧 / 好」才是同意。这样「每次确认」是代码兜底的，
/// 不依赖模型自觉。加了权限也只是「允许发起确认」，不是「可以跳过确认」。
///
/// 【2026-12-20 第二刀修正（评审 P1-2 / P1-4）】
/// 1. 旧版把问句（「确定要删吗？」「可以删吗」「删掉？」）和否定（「我没同意删除」
///    「我还没确认要删」）都当成同意。现在**先排除问句、再排除否定**，认不出来就 false。
/// 2. 光看 user 这一句「好 / 确认」不够：同一句「好」可能是接别的话题。
///    AgentService 另记一个「这一轮问过、等确认」的 pending（按目标 id、10 分钟过期），
///    并可用 <see cref="WasAskedInPreviousTurn"/> 认「模型上一轮纯文字问过」这条主流程。
///    两者都没有时，即使 confirmed=true 且用户说了「删吧」也拒（首轮「删了吧」不直接放行）。
/// 3. 文案拆两组：`*Detail` 是给模型的内部说明（只进 ModelDetail / 日志，**不显示给用户**）；
///    `*UserText` 是给用户的一句话（outcome.Detail，App 直接显示）。
///
/// 【2026-12-22 修稳单（评审 P1-D1 / P1-D3）】
/// 1. 「上一轮问过」收紧成真正的**删除确认问句**：既含删除类词 + 问句标记（？/?/吗），
///    又得像在问「要不要删」（有确认 / 商量线索）；陈述句、已删句（「我帮你删了，还要继续吗？」
///    「已经删掉了」）都不算。
/// 2. 上一轮问句还必须在**点名了这个目标**时才算数（<see cref="WasAskedFor"/> /
///    <see cref="MentionsTarget"/>）：上轮问 A、这轮发 A+B 只认 A；问 A 发 B 不认。
/// 3. 无问号的口语问句（「你确定要删掉这条」「先确认一下删哪条」）不再被当成同意：
///    去掉「同时含 确认/确定/同意 + 删/清/移除」的宽判，只认整句短同意或固定同意短语。
///
/// 放在 Core 是为了让冒烟能直接验证常见同意 / 否定 / 只是提要求三类话。
/// </summary>
public static class HighImpactConfirmGate
{
    // ==================== 给模型的说明（内部指令，只进 ModelDetail / 日志） ====================

    /// <summary>权限没开时回给模型的说明。</summary>
    public const string PermissionOffDetail =
        "高影响操作（删除）默认关，这次没有删。请告诉用户：要删的话，需要他本人到「设置 → AI → AI 权限」里打开「高影响操作」。你不能自己开权限。";

    /// <summary>权限开着、但没带 confirmed 时：让模型先问一句。</summary>
    public const string AskFirstDetail =
        "删除是高影响操作：先问用户一句「确定要删掉…吗？」；用户下一轮明确同意后，再发一次这个动作并带 confirmed=true。这次没有删。";

    /// <summary>模型带了 confirmed=true，但用户这一轮的话不算同意。</summary>
    public const string NotAgreedDetail =
        "用户这一轮没有明确同意删除，这次没有删。先问一句「确定要删掉…吗？」，等他说「确认 / 删吧 / 好」再发。";

    /// <summary>
    /// 模型带了 confirmed=true、用户这句也像同意，但这一轮**还没问过**（没有 pending，
    /// 上一轮 assistant 也不是删除确认问句）。首轮一句「删了吧」或接着别的话题说「好」都落在这里。
    /// </summary>
    public const string NotAskedDetail =
        "删除是高影响操作：这一轮还没问过他，不能直接删。先问用户一句「确定要删掉…吗？」；他下一轮明确同意后，再发一次这个动作并带 confirmed=true。这次没有删。";

    // ==================== 给用户的一句话（outcome.Detail，App 气泡显示） ====================

    /// <summary>权限没开时给用户的一句话。</summary>
    public const string PermissionOffUserText =
        "删除类操作默认没关——要删的话，得你本人到「设置 → AI → AI 权限」里打开「高影响操作」";

    /// <summary>还没删、先确认时给用户的一句话。</summary>
    public const string AskFirstUserText =
        "还没删——先确认一下：真的要删掉吗？";

    /// <summary>模型带了 confirmed，但用户这句话不算明确同意时给用户的一句话。</summary>
    public const string NotAgreedUserText =
        "还没删——还没收到你的明确同意；确认要删的话，回一句「确认删除」";

    /// <summary>「还没问过」和「没带 confirmed」对用户是同一件事：先问一句。</summary>
    public const string NotAskedUserText = AskFirstUserText;

    /// <summary>pending 的有效期：超过 10 分钟没确认，旧的「问过」作废，要重新问。</summary>
    public static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(10);

    /// <summary>问句 / 商量句标记：出现任何一个都不算「同意」。</summary>
    private static readonly string[] QuestionMarkers =
    {
        "？", "?", "吗", "要不要", "是否", "能不能", "可不可以", "想不想", "行不行", "好不好", "要我",
        // 2026-12-22 P1-D3：口语里不带问号 / 吗 的问法。
        // 「你确定删掉这条」「你确认删除这条」也是反问，不是同意（「确定删除」「我确认删除」不受影响）。
        "是不是", "先确认", "确认一下", "确定要", "要删哪", "删哪", "你确定", "你确认"
    };

    /// <summary>
    /// 明确的否定：出现这些就不算同意（优先于肯定词）。
    /// 单字「不 / 别 / 没 / 未」也列进来：宁可把「不错，删吧」当成没认出来，
    /// 也不要再把「我没同意删除」「我还没确认要删」当成同意。
    /// </summary>
    private static readonly string[] Negations =
    {
        "不", "别", "没", "未", "还没", "不要", "不用", "算了", "取消", "不同意", "不确认",
        "先不", "暂不", "不必", "留着", "别动", "别删", "不删", "不想", "拒绝", "再说吧"
    };

    /// <summary>带「没」的肯定说法：先摘掉再查否定词，否则「没问题」会被「没」误伤。</summary>
    private static readonly string[] Reassurances = { "没问题", "没关系" };

    /// <summary>去掉标点空白后整句就是「同意」的短回答。</summary>
    private static readonly HashSet<string> ExactAgreements = new(StringComparer.OrdinalIgnoreCase)
    {
        "好", "好的", "好吧", "好呀", "好嘞", "可以", "可以的", "可以呀", "可以吧",
        "行", "行的", "行吧", "嗯", "嗯嗯", "对", "对的", "是", "是的",
        "确认", "确定", "同意", "没问题", "准了", "批准", "就这么办", "那就删",
        "我确认", "我确定", "我同意",
        "ok", "okay", "yes",
        "删", "删吧", "删了", "删掉", "删掉吧", "删了吧", "删除", "删除吧",
        "确认删除", "确定删除", "确认删掉", "确定删掉", "同意删除", "同意删"
    };

    /// <summary>
    /// 开头可以摘掉的应答词：「好的，删掉」「嗯，确认删除」「好，我确认」。
    /// 只有摘掉后**整句仍是短同意**才算——「好，帮我删掉这条」摘掉「好」不是短同意，仍判 false。
    /// </summary>
    private static readonly string[] LeadingAgreements =
    {
        "好的", "好吧", "好呀", "好嘞", "嗯嗯", "好", "嗯", "行吧", "行", "可以", "对", "是"
    };

    /// <summary>长一点的句子里，只要出现这些「明确同意 + 删除」的说法也算。</summary>
    private static readonly string[] AgreementPhrases =
    {
        "确认删除", "确定删除", "确认删掉", "确定删掉", "同意删除", "同意删", "确认移除",
        "删吧", "删掉吧", "删了吧", "删除吧", "可以删", "就删", "那就删", "就删除", "就删掉",
        "准了", "批准删除", "批准删"
    };

    /// <summary>用户这一轮的话算不算「明确同意这次删除」。</summary>
    public static bool UserConfirmed(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            return false;
        }

        var text = userText.Trim();

        // ① 先排除问句：「确定要删吗？」「删掉？」「可以删吗？」「你确定要删掉这条吗」
        //    都是在问，不是同意（评审 P1-2 实测旧版这几句全被判成 true）。
        if (IsQuestion(text))
        {
            return false;
        }

        // ② 否定优先，但先把「没问题 / 没关系」里的「没」摘掉：
        //    「没问题」是同意；「我没同意删除」「我还没确认要删」是否定。
        var desensitized = StripReassurances(text);
        if (Negations.Any(n => desensitized.Contains(n, StringComparison.Ordinal)))
        {
            return false;
        }

        // ③ 去掉空白和标点后，整句是一个短同意。
        var core = StripPunctuation(text);
        if (IsExactAgreement(core))
        {
            return true;
        }

        // 摘掉「没问题 / 没关系」之后的整句也可能是短同意（如「没问题，删吧」→「删吧」）。
        var coreNoReassurance = StripPunctuation(desensitized);
        if (coreNoReassurance.Length > 0 && IsExactAgreement(coreNoReassurance))
        {
            return true;
        }

        // ④ 明确短语（「删掉吧」「可以删」「那就删」「确认删除」「确定删除」「同意删除」…）。
        //    【2026-12-22 P1-D3】旧版这里还有一条宽判：「同时含 确认/确定/同意 + 删/清/移除」
        //    → 把「你确定要删掉这条」「先确认一下删哪条」「我确认一下要删哪条」都当成了同意。
        //    现在删掉那条宽判：长句里只认固定的同意短语（AgreementPhrases）。
        return AgreementPhrases.Any(p => desensitized.Contains(p, StringComparison.Ordinal));
    }

    /// <summary>这句话是不是问句 / 商量句（含「吗」「？」或「要不要 / 是否 / 能不能…」）。</summary>
    public static bool IsQuestion(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            return false;
        }

        return QuestionMarkers.Any(q => userText.Contains(q, StringComparison.Ordinal));
    }

    /// <summary>
    /// 这句话是不是明确否定（「不要删」「别删了」「算了」「我没同意删除」「还没确认」…）。
    /// AgentService 用它决定要不要清掉 pending：用户都说不删了，旧的「问过」不能留到下一轮。
    /// </summary>
    public static bool IsExplicitNegation(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            return false;
        }

        var desensitized = StripReassurances(userText.Trim());
        return Negations.Any(n => desensitized.Contains(n, StringComparison.Ordinal));
    }

    /// <summary>
    /// 上一轮 assistant 有没有像模像样地问过「要不要删」。
    ///
    /// 【为什么需要它】
    /// 主流程是模型在**纯文字**里问一句（第一轮不发 delete 动作），下一轮用户说「确认」，
    /// 模型再发 delete + confirmed=true。第一轮没有 action 进闸门，服务端没有 pending 可记；
    /// 这时靠历史里那条 assistant 的问句兜住「上一轮确实问过」。
    ///
    /// 历史最后一条是当前 user 消息；取它**之前**的最后一条 assistant 消息，
    /// 交给 <see cref="LooksLikeDeleteConfirmationQuestion"/> 收紧判定：必须是「删除确认问句」。
    /// system 角色忽略。
    ///
    /// 【2026-12-22 P1-D1】这个不带目标的入口保留给旧断言 / 粗判；AgentService 实际放行时
    /// 还要用 <see cref="GetPreviousDeleteQuestion"/> 取出问句、再用 <see cref="MentionsTarget"/>
    /// **按目标名逐个核对**——上轮问 A、这轮发 A+B 只认 A，问 A 发 B 不认。
    /// </summary>
    public static bool WasAskedInPreviousTurn(IReadOnlyList<ChatMessage>? history) =>
        GetPreviousDeleteQuestion(history) is not null;

    /// <summary>
    /// 取上一轮 assistant 的「删除确认问句」全文；不是删除确认问句 / 没有 assistant → null。
    /// 当前 user 消息 = 最后一条 user；在它之前找最近一条 assistant（system 等角色忽略）。
    /// </summary>
    public static string? GetPreviousDeleteQuestion(IReadOnlyList<ChatMessage>? history)
    {
        if (history is null || history.Count == 0)
        {
            return null;
        }

        // 当前 user 消息 = 最后一条 user；在它之前找最近一条 assistant。
        var currentUserIndex = -1;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (string.Equals(history[i].Role, ChatMessage.RoleUser, StringComparison.OrdinalIgnoreCase))
            {
                currentUserIndex = i;
                break;
            }
        }

        if (currentUserIndex < 0)
        {
            return null;
        }

        for (var i = currentUserIndex - 1; i >= 0; i--)
        {
            var message = history[i];
            if (!string.Equals(message.Role, ChatMessage.RoleAssistant, StringComparison.OrdinalIgnoreCase))
            {
                continue; // system 等角色一律忽略：只认 assistant 自己问出的那句。
            }

            return LooksLikeDeleteConfirmationQuestion(message.Text) ? message.Text : null;
        }

        return null;
    }

    /// <summary>
    /// 上一轮的删除确认问句里有没有**点名**这个目标（P1-D1）。
    /// 名字解析不到 / 问句没提它 → false（安全侧：不算问过）。
    /// </summary>
    /// <param name="prefixLength">名字前缀片段长度：事项 / 目标默认 4 字；记忆内容较长，传 6–8。</param>
    public static bool WasAskedFor(IReadOnlyList<ChatMessage>? history, string? targetName, int prefixLength = 4)
    {
        var question = GetPreviousDeleteQuestion(history);
        return question is not null && MentionsTarget(question, targetName, prefixLength);
    }

    /// <summary>
    /// 问句里有没有点名这个目标（P1-D1）。
    ///
    /// 判定（任一命中即算；匹配不上 → false，安全侧）：
    ///   1. 全名包含（2 字以上；单字名只认带引号的全名，免得「买」命中「买猫粮」）；
    ///   2. 目标名前 N 字（默认 4 字；记忆内容用 6 字）被包含——模型把长名字写短了也能认；
    ///   3. 第一个标点 / 空白前的片段（至少 2 字）被包含，如「买猫粮（周末）」→「买猫粮」。
    /// 这是文本启发式：两个名字互为前缀（「买猫粮」与「买猫粮（周末）」）时，问其中一个
    /// 可能同时命中另一个；安全侧靠「问句必须先是删除确认问句 + 用户这一轮明确同意」兜底。
    /// </summary>
    public static bool MentionsTarget(string? questionText, string? targetName, int prefixLength = 4)
    {
        if (string.IsNullOrWhiteSpace(questionText) || string.IsNullOrWhiteSpace(targetName))
        {
            return false;
        }

        var question = questionText.Trim();
        var name = targetName.Trim();
        if (name.Length == 0)
        {
            return false;
        }

        // 1) 全名。
        if (name.Length >= 2)
        {
            if (question.Contains(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        else if (IsQuotedMention(question, name))
        {
            return true;
        }

        // 2) 前 N 字片段（至少 2 字）。名字本身不比 N 长时，全名已在上面判过。
        if (prefixLength >= 2 && name.Length > prefixLength)
        {
            var prefix = name[..prefixLength].Trim();
            if (prefix.Length >= 2 && question.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 3) 第一个标点 / 空白前的片段（至少 2 字）。
        var segment = FirstSegment(name);
        if (segment.Length >= 2 && question.Contains(segment, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>单字名只认被引号包住的全名，避免「买」这种单字命中「买猫粮」。</summary>
    private static bool IsQuotedMention(string question, string name) =>
        question.Contains("「" + name + "」", StringComparison.Ordinal)
        || question.Contains("“" + name + "”", StringComparison.Ordinal)
        || question.Contains("‘" + name + "’", StringComparison.Ordinal)
        || question.Contains("\"" + name + "\"", StringComparison.Ordinal)
        || question.Contains("'" + name + "'", StringComparison.Ordinal);

    /// <summary>名字里第一个标点 / 空白 / 符号之前的片段（去首尾空白）。</summary>
    private static string FirstSegment(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c))
            {
                return name[..i].Trim();
            }
        }

        return name.Trim();
    }

    /// <summary>
    /// assistant 这句话是不是「删除确认问句」（P1-D1 收紧）。
    ///
    /// 必须同时满足：
    ///   a. 有问句标记（？ / ? / 吗）；
    ///   b. 含删除类词（删 / 移除 / 清空 / 清掉 / 清除）；
    ///   c. 像在问「要不要删」——命中确认 / 商量句式（<see cref="DeleteConfirmationCue"/>）；
    ///   d. 不是「已经删了」类已完成陈述（<see cref="CompletedDeleteClaim"/>）。
    ///
    /// 于是：「确定要删掉「买猫粮」这条吗？」「要不要把它删掉？」「我可以删掉「A」吗？」→ true；
    /// 「我帮你删了，还要继续吗？」「已经删掉了」「已经删掉了，还要继续吗？」「好的，已经删掉了。」
    /// 「要我帮你记下来吗？」→ false。
    /// </summary>
    private static bool LooksLikeDeleteConfirmationQuestion(string? assistantText)
    {
        if (string.IsNullOrWhiteSpace(assistantText))
        {
            return false;
        }

        var looksQuestion = assistantText.Contains('？')
                            || assistantText.Contains('?')
                            || assistantText.Contains('吗');
        if (!looksQuestion)
        {
            return false;
        }

        if (CompletedDeleteClaim.IsMatch(assistantText))
        {
            return false;
        }

        return DeleteConfirmationCue.IsMatch(assistantText);
    }

    /// <summary>
    /// 「已经 / 刚才 + 删了 / 删掉了 / 删除」这类已完成陈述。
    /// 「已经删了吗？」「删掉了吗？」也算（那是在问「删了没有」，不是请求确认要不要删）。
    /// </summary>
    private static readonly Regex CompletedDeleteClaim = new(
        @"(?:已经?|刚刚?|刚才)\s*(?:帮你|替你|给你)?\s*(?:把[^，,。！？!?]{0,16})?\s*(?:删掉|删除|删去|删了|删|移除|清空|清掉|清除)"
        + @"|(?:删掉|删除|删去|删了|删|移除|清空|清掉|清除)(?:掉|除|去)?了\s*(?:吗|嘛|没|没有)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 「像在问要不要删」的确认 / 商量句式（配合问句标记使用）：
    ///   A. 确认 / 意愿线索词 + （我 / 帮你 / 把…）+ 删除类词：确定要删掉…、要不要把它删掉、可以删…吗、要我帮你删掉…吗；
    ///   B. 删除类词后面（同一小句内、不跨逗号 / 句号）带 吗 / ？：删掉「A」吗？、删除「A」这条记录吗？
    /// 逗号挡住 B，所以「我帮你删了，还要继续吗？」不会命中；「删掉了，还要继续吗？」也不会。
    /// </summary>
    private static readonly Regex DeleteConfirmationCue = new(
        @"(?:要不要|要不|是否|想不想|能不能|能否|可不可以|可以|能|该不该|需要|需不需要|要|想|确定|确认|决定|打算|准备|现在|直接|先|就|那就|还是)\s*(?:我|让我|帮你|替你|给你)?\s*(?:把|将)?[^，,。！？!?]{0,18}(?:删掉|删除|删去|删了|删|移除|清空|清掉|清除)"
        + @"|(?:删掉|删除|删去|删了|删|移除|清空|清掉|清除)[^，,。！？!?]{0,30}(?:吗|嘛|[？?])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>把「没问题 / 没关系」这类带「没」的肯定说法先摘掉。</summary>
    private static string StripReassurances(string text)
    {
        foreach (var word in Reassurances)
        {
            text = text.Replace(word, string.Empty, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>
    /// 整句（已去标点空白）是不是短同意；允许开头带应答词（「好的，删掉」「嗯，确认删除」）。
    /// </summary>
    private static bool IsExactAgreement(string core)
    {
        if (ExactAgreements.Contains(core))
        {
            return true;
        }

        var rest = core;
        var changed = true;
        while (changed && rest.Length > 0)
        {
            changed = false;
            foreach (var lead in LeadingAgreements)
            {
                if (rest.Length > lead.Length && rest.StartsWith(lead, StringComparison.Ordinal))
                {
                    rest = rest[lead.Length..];
                    changed = true;
                    break;
                }
            }
        }

        return rest.Length > 0 && ExactAgreements.Contains(rest);
    }

    /// <summary>去掉空白与常见中英文标点，便于把「好，的。」之类短同意归一化。</summary>
    private static string StripPunctuation(string text) =>
        Regex.Replace(text, @"[\s，。、！？；：,.!?;:~～…\-—()（）\[\]【】""'“”‘’]", string.Empty);
}
