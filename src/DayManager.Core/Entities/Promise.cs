using DayManager.Core.Enums;

namespace DayManager.Core.Entities;

/// <summary>
/// 一条 AI 的承诺（承诺账）。
/// AI 说"我记着 / 我提醒你 / 到点我叫你"，就真的落一条，到期兑现、过期交代。
/// 承诺 ≠ 任务：承诺有"到期兑现、过期交代"的生命周期，任务没有。
/// 这是"语言的手"和"数据的手"之间的桥——它说出口的每一句"我记着"，都得有个去处。
/// </summary>
public class Promise : SyncEntityBase
{
    /// <summary>承诺做什么。"明天提醒你交房租"。</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>兑现时间，可空。没有明确时间 / 触发事件的承诺不落账（空账污染）。</summary>
    public DateTimeOffset? DueAt { get; set; }

    /// <summary>状态：挂起 / 已兑现 / 已过期 / 已取消。</summary>
    public PromiseStatus Status { get; set; } = PromiseStatus.Pending;

    /// <summary>来源（哪次对话说的），可追溯、好纠正。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>关联到哪个任务，可空。</summary>
    public Guid? RelatedItemId { get; set; }

    /// <summary>靠时间到点，还是等某条任务做完。</summary>
    public PromiseTriggerKind TriggerKind { get; set; } = PromiseTriggerKind.Time;

    /// <summary>
    /// TriggerKind = ItemDone 时，等的是哪条任务。
    ///
    /// 【为什么它和 RelatedItemId 分开】RelatedItemId 是"这条委托跟哪件事有关"（记账用）；
    /// 这个是"什么事件发生才开口"（触发用）。两件事经常是同一条，但语义不能合并——
    /// 合并之后，"关联"改了会顺手改掉触发条件，而界面上看不出这种改动。
    /// </summary>
    public Guid? TriggerItemId { get; set; }
}
