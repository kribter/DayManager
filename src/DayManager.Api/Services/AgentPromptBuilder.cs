using System.Threading;
using System.Threading.Tasks;
using DayManager.Core.Ai;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// 读设置（人设 / 日界）→ 交给 Core 的 <see cref="FriendPrompt"/> 拼薄提示词。
///
/// 【2026-12-22 修稳单 §2 / §4】不再读风格档 / 手写印象：
/// 三档风格和独立的手写印象卡都删了，库里旧行留着不读。
///
/// 【2026-12-19 朋友核心第一刀】旧版 550 行的数据注入全部拿掉：
/// 不再查清单 / 回顾 / 未来 / 悬着的 / 阶段 / 项目 / 画像 / 记忆 / 委托 / 成就 / 规矩 / 当前应用。
/// 要看什么，模型自己调工具（见 FriendPrompt.BuildToolSchema）。
/// 文本本体放 Core，冒烟才能直接算行数、断言没有注入段。
/// </summary>
public sealed class AgentPromptBuilder
{
    private readonly PolicyRepository _policy;

    public AgentPromptBuilder(PolicyRepository policy)
    {
        _policy = policy;
    }

    /// <summary>核心 system prompt（不含工具 schema）。目标 ≤ 100 行。</summary>
    public async Task<string> Build(DateOnly day, DateTimeOffset now, CancellationToken ct)
    {
        var persona = await _policy.GetRawAsync(PolicyKeys.AiPersona, ct);
        var dayStartHour = await _policy.GetDayStartHourAsync(ct);

        return FriendPrompt.Build(persona, day, now, dayStartHour);
    }

    /// <summary>工具清单（短 schema），单独一条 system 消息。</summary>
    public static string BuildToolSchema() => FriendPrompt.BuildToolSchema();
}
