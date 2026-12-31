using DayManager.Api.Models;
using DayManager.Api.Modules.Goals;
using DayManager.Api.Modules.Schedule;
using DayManager.Core.Modules.Chat;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// AI 写工具执行器的统一扩展接口（为后续插件工具接入预留）。
///
/// 内置的 <see cref="ItemTools"/>、<see cref="GoalTools"/> 以及未来通过插件注册的工具执行器
/// 都实现此接口，配合 <c>ToolRegistry</c> 实现「登记 schema → 路由派发 → 统一批撤销」。
/// </summary>
public interface IToolHandler
{
    /// <summary>模块或插件标识（如 "schedule" / "goals" / "plugin.xxx"）。</summary>
    string ModuleName { get; }

    /// <summary>判断该执行器是否负责处理指定的工具名（op）。</summary>
    bool CanHandle(string op);

    /// <summary>执行一批动作并返回回执与撤销批次号。</summary>
    Task<(List<ActionOutcome> Outcomes, Guid? BatchId)> ExecuteAsync(
        IReadOnlyList<AiAction> actions,
        string summary,
        CancellationToken ct = default,
        Guid? batchId = null);
}
