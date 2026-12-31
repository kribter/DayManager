using DayManager.Core.Entities;
using DayManager.App.Modules.Schedule;
using DayManager.Data.Modules.Goals;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// <see cref="IProjectStore"/> 的「本机数据库」实现：一行一层转给 <see cref="ProjectRepository"/>。
///
/// 【为什么不在这里做任何计算】理由同 <see cref="LocalItemStore"/>：
/// 进度、剩余天数这些口径只能有一份，放在 Data 层，两个端共用。
/// </summary>
public sealed class LocalProjectStore(ProjectRepository projects) : IProjectStore
{
    public Task<List<(Project Project, List<Item> Items)>> GetAllWithItemsAsync(CancellationToken ct = default) =>
        projects.GetAllWithItemsAsync(ct);

    public Task<List<ProjectSummary>> GetActiveWithProgressAsync(CancellationToken ct = default) =>
        projects.GetActiveWithProgressAsync(ct);

    public Task<List<ProjectSummary>> GetArchivedWithProgressAsync(CancellationToken ct = default) =>
        projects.GetArchivedWithProgressAsync(ct);

    public Task<List<Item>> GetItemsAsync(Guid projectId, CancellationToken ct = default) =>
        projects.GetItemsAsync(projectId, ct);

    public Task<Project> CreateAsync(string name, DateOnly? targetDate, CancellationToken ct = default) =>
        projects.CreateAsync(name, targetDate, ct);

    public Task RenameAsync(Guid projectId, string name, CancellationToken ct = default) =>
        projects.RenameAsync(projectId, name, ct);

    public Task SetTargetDateAsync(Guid projectId, DateOnly? date, CancellationToken ct = default) =>
        projects.SetTargetDateAsync(projectId, date, ct);

    public Task ArchiveAsync(Guid projectId, CancellationToken ct = default) =>
        projects.ArchiveAsync(projectId, ct);

    public Task UnarchiveAsync(Guid projectId, CancellationToken ct = default) =>
        projects.UnarchiveAsync(projectId, ct);

    public Task<bool> DeleteIfEmptyAsync(Guid projectId, CancellationToken ct = default) =>
        projects.DeleteIfEmptyAsync(projectId, ct);
}
