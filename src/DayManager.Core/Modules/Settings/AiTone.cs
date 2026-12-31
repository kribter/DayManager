using DayManager.Core.Modules.Chat;

namespace DayManager.Core.Modules.Settings;

/// <summary>
/// 人设的清洗与上限。
///
/// 【2026-12-22 修稳单 §2：语气三档已删】
/// 12-21 用户拍板：「把语气删掉，有一点多余了」——三档语气（克制 / 温和 / 直接）
/// 和 500 字人设重叠、可能打架。现在「它怎么说话」只由人设管：
/// 没写人设就走 <see cref="FriendPrompt"/> 里的默认风格段，写了就按人设来。
/// 这个类名保留下来只是不想让只做人设清洗的调用点跟着改名；
/// 三档的常量与解析 / 文案 / 风格 / 反馈方法全部删掉。
///
/// 库存里的旧语气行不迁移、不删除、也不再被任何代码读取。
/// </summary>
public static class AiTone
{
    /// <summary>
    /// 人设最多能写多少字。
    ///
    /// 【为什么给上限，而不是随便写】
    /// 这段每次请求都会拼进系统提示词，是要反复付费、反复占上下文的。
    /// 500 字够写清楚一个身份、一段关系、几句口癖和篇幅要求，
    /// 再多就不是设定，是小说了——而写小说的人有更好的地方写。
    /// </summary>
    public const int MaxPersonaLength = 500;

    /// <summary>
    /// 把界面上填进来的人设收拾干净：去首尾空白、超过上限就截。
    ///
    /// 【为什么截断而不是报错】
    /// 这是他自己的设定文本，截掉尾巴不会让系统出错，只是少了几句；
    /// 而弹一个"你写太多了"要他回去删字，是在给一件不严肃的事上纪律。
    /// </summary>
    public static string NormalizePersona(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

        return text.Length <= MaxPersonaLength ? text : text[..MaxPersonaLength];
    }
}
