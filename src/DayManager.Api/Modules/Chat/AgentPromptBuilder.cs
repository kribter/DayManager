using System.Threading;
using System.Threading.Tasks;
using DayManager.Api.Modules.Memory;
using DayManager.Core.Modules.Chat;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api.Modules.Chat;

/// <summary>
/// 读设置（人设 / 日界 / 记忆摘要）→ 交给 Core 的 <see cref="FriendPrompt"/> 拼薄提示词。
///
/// 【2026-12-22 修稳单 §2 / §4】不再读风格档 / 手写印象：
/// 三档风格和独立的手写印象卡都删了，库里旧行留着不读。
///
/// 【2026-12-23 记忆轮】
/// - 常驻上下文多一段「它现在眼里的你」：读 <see cref="PolicyKeys.AiMemorySummary"/>（由 MemorySummaryService 生成 / 刷新）；
/// - 工具 schema 由 <see cref="ToolRegistry"/>（核心 + 已启用插件）生成，不再写死在 FriendPrompt。
///
/// 【2026-12-19 朋友核心第一刀】旧版 550 行的数据注入全部拿掉：
/// 不再查清单 / 回顾 / 未来 / 悬着的 / 阶段 / 项目 / 画像 / 记忆 / 委托 / 成就 / 规矩 / 当前应用。
/// 要看什么，模型自己调工具（见 ToolRegistry）。
/// </summary>
public sealed class AgentPromptBuilder
{
    private readonly PolicyRepository _policy;
    private readonly ToolRegistry _tools;

    public AgentPromptBuilder(PolicyRepository policy, ToolRegistry? tools = null)
    {
        _policy = policy;
        _tools = tools ?? ToolRegistry.CreateCore();
    }

    /// <summary>核心 system prompt（不含工具 schema）。摘要那段也在里面（≤ 400 字）。</summary>
    public async Task<string> Build(DateOnly day, DateTimeOffset now, CancellationToken ct)
    {
        var persona = await _policy.GetRawAsync(PolicyKeys.AiPersona, ct);
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);
        var summary = await _policy.GetRawAsync(PolicyKeys.AiMemorySummary, ct);

        return FriendPrompt.Build(persona, day, now, dayStartHour, summary);
    }

    /// <summary>工具清单（短 schema）：按注册表里「已启用」的工具生成。</summary>
    public string BuildToolSchema() => _tools.BuildSchema();
}
