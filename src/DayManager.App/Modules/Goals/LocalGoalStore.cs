using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Modules.Goals;

namespace DayManager.App.Modules.Goals;

/// <summary><see cref="IGoalStore"/> 的本机 SQLite 实现，直接委托给 <see cref="GoalRepository"/>。</summary>
public sealed class LocalGoalStore(GoalRepository goals) : IGoalStore
{
    public Task<List<Goal>> GetAllAsync(CancellationToken ct = default) => goals.GetAllAsync(ct);
    public Task<Goal?> GetByIdAsync(Guid id, CancellationToken ct = default) => goals.GetByIdAsync(id, ct);
    public Task<Goal> CreateAsync(string name, string? why, DateTimeOffset? deadline,
        IReadOnlyList<GoalMilestone>? milestones = null, CancellationToken ct = default) =>
        goals.CreateAsync(name, why, deadline, milestones, ct: ct);
    public Task<Goal?> RenameAsync(Guid id, string name, CancellationToken ct = default) => goals.RenameAsync(id, name, ct);
    public Task<Goal?> SetWhyAsync(Guid id, string? why, CancellationToken ct = default) => goals.SetWhyAsync(id, why, ct);
    public Task<Goal?> SetDeadlineAsync(Guid id, DateTimeOffset? deadline, CancellationToken ct = default) => goals.SetDeadlineAsync(id, deadline, ct);
    public Task<Goal?> SetStatusAsync(Guid id, ProjectStatus status, CancellationToken ct = default) => goals.SetStatusAsync(id, status, ct);
    public Task<Goal?> SetMilestonesAsync(Guid id, IReadOnlyList<GoalMilestone> milestones, CancellationToken ct = default) =>
        goals.SetMilestonesAsync(id, milestones, ct);
    public Task<Goal?> SetNextStepAsync(Guid id, GoalNextStep? nextStep, CancellationToken ct = default) =>
        goals.SetNextStepAsync(id, nextStep, ct);
    public Task<Guid?> ScheduleNextStepAsync(Guid id, DateOnly day, TimeSpan? time, CancellationToken ct = default) =>
        goals.ScheduleNextStepAsync(id, day, time, ct);
    public Task<Goal?> CompleteNextStepAsync(Guid id, CancellationToken ct = default) => goals.CompleteNextStepAsync(id, ct);
    public Task<Goal?> DeleteAsync(Guid id, CancellationToken ct = default) => goals.DeleteAsync(id, ct);
}
