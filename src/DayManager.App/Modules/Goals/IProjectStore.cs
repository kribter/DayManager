using DayManager.Core.Entities;
using DayManager.App.Modules.Schedule;
using DayManager.Data.Modules.Goals;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 界面对「大任务（项目）及其下的任务」的全部需求。
///
/// 【和 IItemStore 同一个理由】见那个文件的说明：
/// 界面不该知道数据是本机的还是同步下来的。手机端上来之后，
/// 这里的每个动作在远程实现里对应一个 HTTP 调用，页面一行不用改。
///
/// 【为什么返回 ProjectSummary 而不是裸的 Project】
/// "还剩几天 / 进度几比几 / 下一件是哪条"是算好之后再给界面的——
/// 算法只有一份（在 Data 层），界面不复算。远程实现也必须照这个形状返回，
/// 否则同一个项目在两个端上会显示成两个进度。
/// </summary>
public interface IProjectStore
{
    /// <summary>还在进行的大任务 + 它们底下的任务（日程页「以后」栏要用）。</summary>
    Task<List<(Project Project, List<Item> Items)>> GetAllWithItemsAsync(CancellationToken ct = default);

    /// <summary>进行中的大任务（带进度）。大任务页上半部分。</summary>
    Task<List<ProjectSummary>> GetActiveWithProgressAsync(CancellationToken ct = default);

    /// <summary>已归档的大任务（带进度）。大任务页下半部分。</summary>
    Task<List<ProjectSummary>> GetArchivedWithProgressAsync(CancellationToken ct = default);

    /// <summary>某个大任务下的全部任务（详情页的树）。</summary>
    Task<List<Item>> GetItemsAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>新建大任务。</summary>
    Task<Project> CreateAsync(string name, DateOnly? targetDate, CancellationToken ct = default);

    /// <summary>改名。</summary>
    Task RenameAsync(Guid projectId, string name, CancellationToken ct = default);

    /// <summary>改目标日期（null = 还没定）。</summary>
    Task SetTargetDateAsync(Guid projectId, DateOnly? date, CancellationToken ct = default);

    /// <summary>收起（归档）。</summary>
    Task ArchiveAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>放回进行中。</summary>
    Task UnarchiveAsync(Guid projectId, CancellationToken ct = default);

    /// <summary>删掉一个空的大任务（有子任务的删不掉）。</summary>
    Task<bool> DeleteIfEmptyAsync(Guid projectId, CancellationToken ct = default);
}
