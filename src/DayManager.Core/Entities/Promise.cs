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

    /// <summary>触发条件：靠时间到点，还是等某条任务做完。</summary>
    public PromiseTriggerKind TriggerKind { get; set; } = PromiseTriggerKind.Time;

    /// <summary>
    /// 委托列表里显示的时刻。
    ///
    /// 【为什么整点 0 点只显示日期】没给时刻的委托落在「那天日界」（默认 0 点），
    /// 那个 00:00 是系统的锚，不是用户说过的钟点——显示成「12-13 00:00」
    /// 会让他以为自己在 0 点被叫醒。所以这种只显示日期。
    /// （计算属性，不进库；同 <see cref="UserRule.Summary"/>。）
    /// </summary>
    public string DueText => DueAt is { } d
        ? (d.Hour == 0 && d.Minute == 0 ? $"{d:MM-dd}" : $"{d:MM-dd HH:mm}")
        : string.Empty;

    /// <summary>
    /// TriggerKind = ItemDone 时，等的是哪条任务。
    ///
    /// 【为什么它和 RelatedItemId 分开】RelatedItemId 是"这条委托跟哪件事有关"（记账用）；
    /// 这个是"什么事件发生才开口"（触发用）。两件事经常是同一条，但语义不能合并——
    /// 合并之后，"关联"改了会顺手改掉触发条件，而界面上看不出这种改动。
    /// </summary>
    public Guid? TriggerItemId { get; set; }

    /// <summary>引用的记忆条目 id（WP1/WP2 联动：删除被引用的记忆时，该约定自动切入已静默）。</summary>
    public Guid? MemoryRefId { get; set; }

    /// <summary>是否已静默（WP1/WP2：进行中 vs 已静默）。</summary>
    public bool IsSilenced { get; set; }

    /// <summary>WP2 规则第 1 行「触发」：何时 + 调用什么扩展/数据。</summary>
    public string TriggerRule { get; set; } = string.Empty;

    /// <summary>WP2 规则第 2 行「动作」：只告诉、给方案，或明确授权的直接做。</summary>
    public string ActionRule { get; set; } = string.Empty;

    /// <summary>WP2 规则第 3 行「边界」：遇时间冲突、登录过期或高影响操作停下来问。</summary>
    public string BoundaryRule { get; set; } = string.Empty;

    /// <summary>WP2 强弱时效：Strong 不受勿扰拦截且 30s 超时走本地模板。</summary>
    public PromiseUrgency Urgency { get; set; } = PromiseUrgency.Weak;

    /// <summary>是否为周期性约定（一次性完成或过期自动收走，周期性连续 3 次未回应/报错自动静默）。</summary>
    public bool IsRecurring { get; set; }

    /// <summary>周期触发表达式（如 daily:08:30 / weekly:SUN:21:00）。</summary>
    public string? ScheduleExpr { get; set; }

    /// <summary>连续未读/未回应次数（周期性达到 3 次自动静默）。</summary>
    public int ConsecutiveIgnored { get; set; }

    /// <summary>连续执行报错次数（周期性达到 3 次自动静默）。</summary>
    public int ConsecutiveErrors { get; set; }

    /// <summary>最近一次触发时刻。</summary>
    public DateTimeOffset? LastTriggeredAt { get; set; }

    /// <summary>列表展示状态文案（计算属性，不入库）。</summary>
    public string StateLabel => IsSilenced ? "已静默" : "进行中";

    /// <summary>是否有 3 行结构化规则可展开查看（计算属性，不入库）。</summary>
    public bool HasStructuredRules =>
        !string.IsNullOrWhiteSpace(TriggerRule)
        || !string.IsNullOrWhiteSpace(ActionRule)
        || !string.IsNullOrWhiteSpace(BoundaryRule);
}
