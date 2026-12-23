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
