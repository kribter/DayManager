using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Modules.Schedule;

namespace DayManager.Data.Modules.Goals;

/// <summary>
/// 一个目标在某一时刻的样子（用于撤销与冲突检测）。
///
/// 【为什么不能直接存整个 Project】
/// 和 ItemSnapshot 同一个理由：Version / UpdatedAt / DeviceId 这些同步元数据每次保存都变，
/// 拿整条记录比较的话，哪怕业务字段一个没动，前后快照也永远不相等——冲突检测就永远报冲突。
/// 这里只挑目标的业务字段：Name / Description(Why) / TargetDate / Status /
/// 路标 / 已走过 / 下一段 / 下一段链接 / 是否已删。
///
/// 【JSON 列为什么也进快照】
/// 旧 Project 的「阶段 / 拆解」不在目标卡上，也不该被撤销碰；新 4 列才是目标业务数据。
/// 三个 JSON 列经 GoalJson 重新归一化后再写进快照：GoalTools 拍的是 Goal 域模型，
/// 撤销时拍的是 Project 实体，两条路径必须得到逐字节相同的字符串，否则撤销永远判冲突。
///
/// 【时间归一化】
/// 同 ItemSnapshot.Norm：本地偏移 / 亚毫秒精度在落库后都会变，不归一化就会「永远冲突」。
/// </summary>
public sealed record GoalSnapshot
{
    public string Name { get; init; } = string.Empty;

    /// <summary>就是 Goal.Why（复用 Project.Description）。</summary>
    public string? Description { get; init; }

    public DateTimeOffset? TargetDate { get; init; }

    public ProjectStatus Status { get; init; }

    public string? GoalMilestonesJson { get; init; }

    public string? GoalWalkedJson { get; init; }

    public string? GoalNextStepJson { get; init; }

    public Guid? GoalNextStepItemId { get; init; }

    public bool IsDeleted { get; init; }

    private static DateTimeOffset? Norm(DateTimeOffset? value)
    {
        if (value is null)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(value.Value.ToUniversalTime().ToUnixTimeMilliseconds());
    }

    /// <summary>从域模型（GoalTools 执行前后拍的样子）抽快照。</summary>
    public static GoalSnapshot From(Goal goal) => new()
    {
        Name = goal.Name,
        Description = goal.Why,
        TargetDate = Norm(goal.Deadline),
        Status = goal.Status,
        GoalMilestonesJson = GoalJson.SerializeMilestones(goal.Milestones),
        GoalWalkedJson = GoalJson.SerializeWalked(goal.Walked),
        GoalNextStepJson = GoalJson.SerializeNextStep(goal.NextStep),
        GoalNextStepItemId = goal.NextStepItemId,
        IsDeleted = goal.IsDeleted
    };

    /// <summary>从存储实体（撤销时拿到的 Project，含软删）抽快照。</summary>
    public static GoalSnapshot From(Project project) => new()
    {
        Name = project.Name,
        Description = project.Description,
        TargetDate = Norm(project.TargetDate),
        Status = project.Status,
        GoalMilestonesJson = GoalJson.SerializeMilestones(GoalJson.ParseMilestones(project.GoalMilestonesJson)),
        GoalWalkedJson = GoalJson.SerializeWalked(GoalJson.ParseWalked(project.GoalWalkedJson)),
        GoalNextStepJson = GoalJson.SerializeNextStep(GoalJson.ParseNextStep(project.GoalNextStepJson)),
        GoalNextStepItemId = project.GoalNextStepItemId,
        IsDeleted = project.DeletedAt != null
    };

    /// <summary>
    /// 把快照写回实体（撤销）。
    /// 软删标记按快照恢复：IsDeleted=false → 清墓碑（撤销「删除」）；IsDeleted=true → 补墓碑（撤销「新建」）。
    /// 【为什么不碰旧阶段 / 拆解数据】快照里没有它们，ApplyTo 就一个字段都不动——
    /// 目标改名 / 重排路标之后撤销，旧阶段数据依旧原样在库里。
    /// </summary>
    public void ApplyTo(Project project)
    {
        project.Name = Name;
        project.Description = Description;
        project.TargetDate = TargetDate;
        project.Status = Status;
        project.GoalMilestonesJson = GoalMilestonesJson;
        project.GoalWalkedJson = GoalWalkedJson;
        project.GoalNextStepJson = GoalNextStepJson;
        project.GoalNextStepItemId = GoalNextStepItemId;
        project.DeletedAt = IsDeleted ? (project.DeletedAt ?? DateTimeOffset.Now) : null;
    }
}
