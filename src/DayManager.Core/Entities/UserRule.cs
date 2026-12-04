using DayManager.Core.Enums;

namespace DayManager.Core.Entities;

/// <summary>
/// 一条用户定的规矩（定稿：「规则不是记忆」——要落成结构化约束，由代码执行）。
///
/// 【为什么必须结构化，不能只写在提示词里】
/// 模型会忘，代码不会。「周五别给我排事」写进提示词，换一次上下文、换一个模型就可能失效，
/// 而它失效的方式是安静的（周五又排满了），用户只会觉得"它又忘了"。
/// 所以三样东西各自有独立字段：什么时候不管用（时间）、哪些对象不该提（范围）、
/// 以及原话（SourceText，方便他自己看懂当时是怎么说的、也方便改）。
///
/// 【三类】
/// - `TimeUnavailable`：某段时间不排事（周五、考试周）；
/// - `ObjectExempt`：某些对象别提/别催（某个项目、某类应用）；
/// - `Tone`：说话方式（短一点、别报数字）——这一类只影响措辞，不拦任何行为。
/// </summary>
public class UserRule : SyncEntityBase
{
    /// <summary>哪一类规矩。</summary>
    public RuleKind Kind { get; set; } = RuleKind.TimeUnavailable;

    /// <summary>作用范围。</summary>
    public RuleScope Scope { get; set; } = RuleScope.Weekday;

    /// <summary>
    /// 范围的值。
    /// 时间型：星期几（`Monday`…`Sunday`）或 `Exam`（考试周，先不做具体日期）；
    /// 对象型：项目名 / 应用名；语气型：空。
    /// </summary>
    public string ScopeValue { get; set; } = string.Empty;

    /// <summary>生效起始日，可空（空 = 从今天起）。</summary>
    public DateTimeOffset? FromAt { get; set; }

    /// <summary>生效结束日，可空（空 = 一直有效）。考试周这类需要它。</summary>
    public DateTimeOffset? ToAt { get; set; }

    /// <summary>他当时怎么说的（原话，之后要能看懂这条凭什么存在）。</summary>
    public string SourceText { get; set; } = string.Empty;

    /// <summary>生效 / 停用。停用不是删除：他可能只是"这周先不管"。</summary>
    public RuleStatus Status { get; set; } = RuleStatus.Active;

    /// <summary>给界面看的一句话（"周五不排事"）。</summary>
    public string Summary => Kind switch
    {
        RuleKind.TimeUnavailable => $"{WeekdayName(ScopeValue)}不排事",
        RuleKind.ObjectExempt => $"{ScopeValue} 别提、别催",
        RuleKind.Tone => string.IsNullOrWhiteSpace(ScopeValue) ? "说话方式" : ScopeValue,
        _ => ScopeValue
    };

    private static string WeekdayName(string value) => value switch
    {
        "Monday" => "周一",
        "Tuesday" => "周二",
        "Wednesday" => "周三",
        "Thursday" => "周四",
        "Friday" => "周五",
        "Saturday" => "周六",
        "Sunday" => "周日",
        "Weekend" => "周末",
        _ => value
    };
}
