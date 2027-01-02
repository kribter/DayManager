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

        // Phase 1.5 · W3 铁律 ①：确定性注入当前时刻、日界今天与未来 14 天「日期 ↔ 星期」对照表
        basePrompt += "\n\n" + DayManager.Core.Common.CalendarPromptTable.Build14DayTable(day, now, dayStartHour);

        // Phase 1.5 · W2：粗排程三分边界与诚实护栏
        basePrompt += "\n\n【排程三分边界与诚实护栏】\n"
            + "- 三类时间分离：截止日（dueDate）/ 预计总用时（estimateMinutes）/ 本次投入（sessionMinutes）独立保留、互不覆盖；只知开始时间时结束时间留空不瞎填；同一粗时段允许多条普通待办，不编造起止分钟。\n"
            + "- 三分决策：① 用户明确交代或有效约定已授权且无需取舍 → 直接落库、简短回执、附撤回；② AI 主动优化或推测 → 只给草案与理由，不擅自覆盖原清单；③ 有歧义且猜错会撞硬性安排/错过截止 → 只问能决定下一步的 1 个问题，其余明确且互不依赖的项照常先办妥。\n"
            + "- 诚实不瞎报：同一粗时段多条普通待办不算撞车；存在未估时任务时严禁反推宣称「还空 X 小时」；改期保持原成立安排不动（最小波及）；单次拒绝排程建议绝不自动升格为长期规矩；工具报错必须直说失败原因，严禁伪装办妥。";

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
