using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Data.Modules.Memory;

/// <summary>
/// 一条记忆在某个时刻的样子（留痕 + 撤销 + 冲突检测用，2026-12-22 留痕与撤销设计稿）。
///
/// 【为什么和 ItemSnapshot 一样显式列字段、不直接序列化实体】
/// 实体带着 Version / UpdatedAt / DeviceId 这些同步元数据，每次保存都变；拿整条比会永远判冲突。
/// 这里只挑业务字段：内容、出处、主体、是否已软删（墓碑）。
///
/// 撤销语义：
///   BeforeJson == null  → 这条是 AI 新建的 → 撤销 = 软删（留墓碑）；
///   BeforeJson != null  → 改 / 删 → 把 Before 写回去（删的撤销 = 清墓碑救回来）。
/// 冲突：当前快照 != AfterJson → 这之后又被改过（你改的，或它后来又动过）→ 不硬覆盖。
/// </summary>
public sealed record MemorySnapshot
{
    public string Content { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;

    /// <summary>主体：你 / 它 / 你们（撤销时一起还原）。</summary>
    public MemorySubject Subject { get; init; } = MemorySubject.You;

    /// <summary>三分类（WP1）：偏好 / 规矩 / 近况。</summary>
    public MemoryCategory Category { get; init; } = MemoryCategory.Preference;

    /// <summary>四档生命周期（WP1）：常驻 / 阶段 / 短期 / 待确认。</summary>
    public MemoryLifecycle Lifecycle { get; init; } = MemoryLifecycle.Permanent;

    /// <summary>到期时间（可空）。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>连续否掉次数。</summary>
    public int RejectCount { get; init; }

    /// <summary>用户是否手动编辑过。</summary>
    public bool UserEdited { get; init; }

    /// <summary>软删了没有（墓碑）。墓碑时刻不进快照，和 ItemSnapshot.IsDeleted 同一套做法。</summary>
    public bool IsDeleted { get; init; }

    public static MemorySnapshot From(AiMemory memory) => new()
    {
        Content = memory.Content,
        Reason = memory.Reason,
        Subject = memory.Subject,
        Category = memory.Category,
        Lifecycle = memory.Lifecycle,
        ExpiresAt = memory.ExpiresAt,
        RejectCount = memory.RejectCount,
        UserEdited = memory.UserEdited,
        IsDeleted = memory.DeletedAt != null
    };

    public void ApplyTo(AiMemory memory)
    {
        memory.Content = Content;
        memory.Reason = Reason;
        memory.Subject = Subject;
        memory.Category = Category;
        memory.Lifecycle = Lifecycle;
        memory.ExpiresAt = ExpiresAt;
        memory.RejectCount = RejectCount;
        memory.UserEdited = UserEdited;
        memory.DeletedAt = IsDeleted ? (memory.DeletedAt ?? DateTimeOffset.Now) : null;
    }
}
