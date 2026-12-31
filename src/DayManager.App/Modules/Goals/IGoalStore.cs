using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Modules.Schedule;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 界面对「目标（路标 / 下一段 / 已走过）」的窄接口（与 IItemStore / IProjectStore 对齐）。
/// 后续切换远程同步 / 手机端时，只需替换为 RemoteGoalStore，无需修改页面与 ViewModel。
/// </summary>
public interface IGoalStore
{
    Task<List<Goal>> GetAllAsync(CancellationToken ct = default);
    Task<Goal?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<Goal> CreateAsync(string name, string? why, DateTimeOffset? deadline,
        IReadOnlyList<GoalMilestone>? milestones = null, CancellationToken ct = default);
    Task<Goal?> RenameAsync(Guid id, string name, CancellationToken ct = default);
    Task<Goal?> SetWhyAsync(Guid id, string? why, CancellationToken ct = default);
    Task<Goal?> SetDeadlineAsync(Guid id, DateTimeOffset? deadline, CancellationToken ct = default);
    Task<Goal?> SetStatusAsync(Guid id, ProjectStatus status, CancellationToken ct = default);
    Task<Goal?> SetMilestonesAsync(Guid id, IReadOnlyList<GoalMilestone> milestones, CancellationToken ct = default);
    Task<Goal?> SetNextStepAsync(Guid id, GoalNextStep? nextStep, CancellationToken ct = default);
    Task<Guid?> ScheduleNextStepAsync(Guid id, DateOnly day, TimeSpan? time, CancellationToken ct = default);
    Task<Goal?> CompleteNextStepAsync(Guid id, CancellationToken ct = default);
    Task<Goal?> DeleteAsync(Guid id, CancellationToken ct = default);
}
