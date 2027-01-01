namespace DayManager.Core.Entities;

/// <summary>
/// 一条 AI 关于用户的记忆（语义条目）。
/// 画像存数字、记忆存话——这是"管家记得你"的落点，和画像一起构成 AI 认识一个人的全部依据。
/// </summary>
public class AiMemory : SyncEntityBase
{
    /// <summary>记忆本身。"他的目标是 X 考试"。</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>
    /// 这条属于哪一本：你 / 它 / 你们（2026-12-22 记忆系统三主体）。
    /// 旧数据默认 You；迁移只加列、加默认值，不动旧行。
    /// </summary>
    public DayManager.Core.Enums.MemorySubject Subject { get; set; } = DayManager.Core.Enums.MemorySubject.You;

    /// <summary>为什么记这条。"他亲口说的，排计划用得上"。可看界面里展示，也让用户判断记得对不对。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>关联到哪个任务（成就 = 挂在任务下的收获记忆）。空 = 普通记忆。</summary>
    public Guid? RelatedItemId { get; set; }

    /// <summary>记忆三分类（WP1）：偏好 / 规矩 / 近况。</summary>
    public DayManager.Core.Enums.MemoryCategory Category { get; set; } = DayManager.Core.Enums.MemoryCategory.Preference;

    /// <summary>记忆四档生命周期（WP1）：常驻 / 阶段 / 短期 / 待确认。</summary>
    public DayManager.Core.Enums.MemoryLifecycle Lifecycle { get; set; } = DayManager.Core.Enums.MemoryLifecycle.Permanent;

    /// <summary>阶段或短期记忆的到期时刻（UTC 毫秒存储）。空表示无固定到期点（短期按 7 天未提及兜底）。</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>最近一次被对话提及/确认的时刻（短期 7 天未提及兜底依据）。</summary>
    public DateTimeOffset? LastMentionedAt { get; set; }

    /// <summary>在日程建议或提醒中被用户连续否掉的次数；达到 2 次自动转入待确认。</summary>
    public int RejectCount { get; set; }

    /// <summary>用户是否手动编辑过该条目；为 true 时每日整理绝不擅自改写。</summary>
    public bool UserEdited { get; set; }

    /// <summary>界面显示的分类标签（计算属性，不入库）。</summary>
    public string CategoryLabel => Category switch
    {
        DayManager.Core.Enums.MemoryCategory.Rule => "规矩",
        DayManager.Core.Enums.MemoryCategory.Recent => "近况",
        _ => "偏好"
    };

    /// <summary>界面显示的生命周期小标（计算属性，不入库）。</summary>
    public string LifecycleLabel => Lifecycle switch
    {
        DayManager.Core.Enums.MemoryLifecycle.Phase => "阶段",
        DayManager.Core.Enums.MemoryLifecycle.ShortTerm => "短期",
        DayManager.Core.Enums.MemoryLifecycle.NeedsConfirm => "待确认",
        _ => "常驻"
    };

    /// <summary>是否处于待确认状态（计算属性，供界面标黄与展示双出口按钮）。</summary>
    public bool IsNeedsConfirm => Lifecycle == DayManager.Core.Enums.MemoryLifecycle.NeedsConfirm;

    /// <summary>
    /// 界面上显示"什么时候记的"。
    ///
    /// 【为什么要显示时间】50 条平铺在一起、没有时间，他没法判断
    /// 「这条还成立吗」——三个月前的一句偏好和上周的偏好，分量完全不同。
    /// （计算属性，不进库；同 <see cref="UserRule.Summary"/>。）
    /// </summary>
    public string CreatedText => CreatedAt == default
        ? string.Empty
        : CreatedAt.LocalDateTime.ToString("yyyy-MM-dd");
}
