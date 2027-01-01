using System.Threading;
using System.Threading.Tasks;
using DayManager.Api.Modules.Memory;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// 读设置（人设 / 日界 / 记忆摘要 / 进行中约定 1 行标题）→ 交给 Core 的 <see cref="FriendPrompt"/> 拼薄提示词。
/// </summary>
public sealed class AgentPromptBuilder
{
    private readonly PolicyRepository _policy;
    private readonly ToolRegistry _tools;
    private readonly PromiseRepository? _promises;

    public AgentPromptBuilder(PolicyRepository policy, ToolRegistry? tools = null, PromiseRepository? promises = null)
    {
        _policy = policy;
        _tools = tools ?? ToolRegistry.CreateCore();
        _promises = promises;
    }

    /// <summary>核心 system prompt（不含工具 schema）。摘要那段也在里面（≤ 400 字）。</summary>
    public async Task<string> Build(DateOnly day, DateTimeOffset now, CancellationToken ct)
    {
        var persona = await _policy.GetRawAsync(PolicyKeys.AiPersona, ct);
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);
        var summary = await _policy.GetRawAsync(PolicyKeys.AiMemorySummary, ct);

        var basePrompt = FriendPrompt.Build(persona, day, now, dayStartHour, summary);
        if (_promises is not null)
        {
            var active = await _promises.GetActiveAsync(ct);
            if (active.Count > 0)
            {
                basePrompt += "\n\n【进行中的约定（仅标题；执行或修改前先调 query_promises 看 3 行规则）】"
                    + string.Join("；", active.Select(p => p.Content).Take(12));
            }
        }

        return basePrompt;
    }

    /// <summary>工具清单（短 schema）：按注册表里「已启用」的工具生成。</summary>
    public string BuildToolSchema() => _tools.BuildSchema();
}
