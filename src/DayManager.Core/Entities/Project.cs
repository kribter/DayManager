using DayManager.Core.Enums;

namespace DayManager.Core.Entities;

/// <summary>
/// 项目，两级结构（项目 → 任务）中的上层。
///
/// 【为什么要有项目这一层】
/// 你选择了两级结构而不是简单的单层标签。区别在于：
/// 单层标签只能回答"这一条属于哪个类别"；
/// 有了项目，系统才能算出"毕设完成到 60% 了"这种进度感，
/// 而进度感恰恰是对抗"高估自己 → 完不成 → 挫败"这条链路的关键正反馈素材。
/// </summary>
public class Project : SyncEntityBase
{
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// 项目颜色，用于日历和列表里区分视觉（存十六进制字符串，如 "#4C8DFF"）。
    /// </summary>
    public string? Color { get; set; }

    /// <summary>
    /// 项目目标完成日期。可以为空——很多项目一开始并不知道什么时候能做完。
    /// </summary>
    public DateTimeOffset? TargetDate { get; set; }

    public ProjectStatus Status { get; set; } = ProjectStatus.Active;

    // ---------- 目标扩展列（2026-12-20 第二刀） ----------
    //
    // 【为什么在 Project 上旁路加 4 列，而不是新建 Goal 表】
    // 目标本体复用旧 Project（Name / Description=为什么 / TargetDate=截止 / Status），
    // 旧 9 个项目和旧阶段/拆解数据一个字段都不动；新东西只往这 4 列里放。
    // 旧项目这四列是 null → 读出来就是「无路标的旧目标」。
    // JSON 的读写口径统一在 Core/Entities/Goal.cs 的 GoalJson；不要绕过它直接拼字符串。

    /// <summary>路标 JSON：<c>[{"id":"...","title":"定题","done":true,"doneAt":"..."}]</c>。null = 还没拆路标。</summary>
    public string? GoalMilestonesJson { get; set; }

    /// <summary>已走过 JSON：<c>[{"id":"...","title":"读完 3 篇文献","kind":"step","doneAt":"..."}]</c>。</summary>
    public string? GoalWalkedJson { get; set; }

    /// <summary>下一段 JSON：<c>{"title":"...","notes":"...","estimateMinutes":25}</c>。null = 还没定下一段。</summary>
    public string? GoalNextStepJson { get; set; }

    /// <summary>下一段排进日程后挂的那条 Item。删日程 / 标题变了 / 下一段清了会断开关联（旧日程本身保留）。</summary>
    public Guid? GoalNextStepItemId { get; set; }

    /// <summary>
    /// 挂在下面的所有任务 / 日程。
    ///
    /// 【为什么这里是 ICollection 且 set 是 private】
    /// 这是 EF Core 的导航属性，靠它才能写出 "查出这个项目连同它所有任务" 这种关联查询。
    /// set 设为 private 是为了禁止外部直接替换整个集合；只能通过 Add / Remove 增删元素，
    /// 这样 EF Core 才能正常追踪变动。赋初始值是为了避免集合为 null 导致空引用异常。
    /// </summary>
    public ICollection<Item> Items { get; private set; } = new List<Item>();
}
