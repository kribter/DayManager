using System.Text.RegularExpressions;

namespace DayManager.Core.Modules.Chat;

/// <summary>
/// 「记成一条规矩」之前的确认闸门：用户这一轮到底有没有明确同意。
///
/// 【为什么需要它】
/// 规矩是长期约束（"周五别给我排事"），由代码真的执行。模型现在会先问
/// 「要不要记成规矩？」，但**它也可能不问就落表**——那就变成它替用户定规矩。
/// 只在提示词里写"必须问过"没用（同类问题在"说做完了"那里已经验证过），
/// 所以服务端加一道：`add_rule` 必须带 `userConfirmed=true`，
/// **而且用户这一轮的话本身得是同意**——模型说"他同意了"不算。
///
/// 【为什么是关键词/短句判断，而不是让模型判断】
/// 判据本来就很窄：用户在回答「要不要记成规矩？」时，通常只会说
/// 「好」「嗯」「可以」「记吧」「行」「没问题」。把这几种常见说法认出来就够；
/// 认不出来时**宁可拒收让模型再问一次**，也不要替用户把规矩记下去。
///
/// 【放在 Core】
/// 冒烟要能把常见同意 / 不同意 / 直接陈述规矩三类句子各断言一遍。
/// </summary>
public static class RuleConfirmGate
{
    /// <summary>明确的否定：出现这些就不算同意（优先于肯定词）。</summary>
    private static readonly string[] Negations =
    {
        "不用", "不要记", "不记", "别记", "不行", "不好", "不可以", "不能",
        "算了", "取消", "先不", "没必要", "不想", "不必"
    };

    /// <summary>
    /// 句首明确应下再复述规矩（「好，以后周五别给我排事」「行吧，你记着」）。
    /// 只认"肯定词 + 逗号/句号"——「好烦，以后……」不算。
    /// </summary>
    private static readonly Regex LeadingAgreement = new(
        @"^(嗯+|好的?|行吧?|可以|对|是|当然|没问题)[，,、。.!！~]",
        RegexOptions.Compiled);

    /// <summary>句子里的明确同意短语（只要出现就够，如「嗯，记吧」）。</summary>
    private static readonly string[] AgreementPhrases =
    {
        "记吧", "记下", "记上", "记一下", "记下来", "记成规矩", "记一条", "可以记",
        "帮我记", "没问题", "同意", "确认", "就这么办", "那就记", "麻烦记", "要记"
    };

    /// <summary>整句就是"同意"的短回答（去掉标点空白后完全匹配）。</summary>
    private static readonly string[] ExactAgreements =
    {
        "好", "好的", "好呀", "好啊", "好嘞", "好哒", "好好", "嗯", "嗯嗯", "行", "行吧", "行啊",
        "可以", "可以呀", "可以啊", "可以的", "对", "对的", "是", "是的", "要", "要的",
        "当然", "准", "记吧", "记下", "记上", "记一下", "记下来", "记成规矩", "ok", "okay", "yes"
    };

    /// <summary>短句模式：一个肯定词 + 语气词（「好吧」「可以的」「嗯嗯」）。</summary>
    private static readonly Regex ShortAgreement = new(
        @"^(嗯+|好+|行|对|是|要|可以|当然|准|ok|okay|yes)[啊呀吧了哈嘛~的]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>用户这一轮的话算不算"明确同意记成规矩"。</summary>
    public static bool UserAgreed(string? userText)
    {
        if (string.IsNullOrWhiteSpace(userText))
        {
            return false;
        }

        var text = userText.Trim();

        // 否定优先：「不用记」「别记了」里也可能带"记"字，不能被后半段带偏。
        if (Negations.Any(n => text.Contains(n, StringComparison.Ordinal)))
        {
            return false;
        }

        if (AgreementPhrases.Any(p => text.Contains(p, StringComparison.Ordinal)))
        {
            return true;
        }

        // 「好，以后周五别给我排事」：应下了，顺带把规矩又说了一遍。
        if (LeadingAgreement.IsMatch(text))
        {
            return true;
        }

        // 去掉标点、空白后再看是不是一句短回答。
        var core = Regex.Replace(text, @"[\s，。、！？,.!?~～…·\-—_:：;；""'“”‘’()（）\[\]【】]", string.Empty);

        if (ExactAgreements.Any(x => string.Equals(core, x, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return core.Length <= 8 && ShortAgreement.IsMatch(core);
    }

    /// <summary>
    /// 给模型的拒收理由：没确认过就让它先问一句。
    ///
    /// 【为什么让模型"先问一句"而不是直接丢弃】
    /// 用户可能本来就想记（只是模型跳过了确认）。把这件事变成一句问话，
    /// 下一轮他说「好」，规矩就正常落下；直接丢掉的话，他以为记了其实没记。
    /// </summary>
    public const string AskFirstDetail = "还没问他同不同意，先问一句「可以记成一条规矩吗」";

    /// <summary>用户没明确同意、但模型自称已确认时的拒收理由。</summary>
    public const string NotAgreedDetail = "他这轮没明确同意，先问一句「可以记成一条规矩吗」";
}
