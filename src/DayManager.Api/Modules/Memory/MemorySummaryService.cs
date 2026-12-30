using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Ai;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// 「它现在眼里的你」：从记忆条目提炼的 200–300 字只读摘要（2026-12-21 记忆系统设计稿 §4.1）。
///
/// 【怎么保证新鲜】
/// 每条摘要绑定一枚「条目签名」（<see cref="MemorySummaryText.ComputeSignature"/>：你 / 你们 两本的 id+主体+内容）。
/// 取摘要时比一下：签名没变、摘要还在 → 直接用；变了 / 还没有 → 调一次模型重算并存回 policy。
/// 所以增 / 改 / 删 / 撤销记忆之后不用谁记得去“标脏”：签名天然对不上。
/// 每次重算都从当前条目出发，不拿旧摘要滚雪球（防漂）。
///
/// 【调模型失败怎么办】
/// 保留旧摘要（没有就空），绝不让一次摘要生成失败把对话 / 我页弄挂；下次再试。
///
/// 常驻 prompt 在 AgentPromptBuilder.Build 里读 PolicyKeys.AiMemorySummary；
/// 我页通过 POST /api/memories/summary 触发本服务 EnsureFresh。
/// </summary>
public sealed class MemorySummaryService
{
    private readonly AiProxy _proxy;
    private readonly MemoryRepository _memories;
    private readonly PolicyRepository _policy;
    private readonly ILogger<MemorySummaryService> _logger;

    /// <summary>同一时刻只让一个摘要生成在跑：App 刚开我页 + 同时发一句对话，别花两次模型调用。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MemorySummaryService(
        AiProxy proxy,
        MemoryRepository memories,
        PolicyRepository policy,
        ILogger<MemorySummaryService> logger)
    {
        _proxy = proxy;
        _memories = memories;
        _policy = policy;
        _logger = logger;
    }

    /// <summary>只读已存的摘要（不调模型）。</summary>
    public async Task<string> GetStoredAsync(CancellationToken ct = default) =>
        await _policy.GetRawAsync(PolicyKeys.AiMemorySummary, ct) ?? string.Empty;

    /// <summary>
    /// 确保摘要跟当前条目一致：一致就返回已存的；不一致 / 没有就重算。
    /// <paramref name="force"/> = 不管签名都重算（测试 / 手动刷新用）。
    /// 返回当前可用的摘要（失败时可能是旧的，可能为空，不抛）。
    /// </summary>
    public async Task<string> EnsureFreshAsync(AiOverride? ai = null, bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var all = await _memories.GetAllAsync(ct);
            var signature = MemorySummaryText.ComputeSignature(all);
            var stored = await _policy.GetRawAsync(PolicyKeys.AiMemorySummary, ct) ?? string.Empty;
            var storedSig = await _policy.GetRawAsync(PolicyKeys.AiMemorySummarySignature, ct) ?? string.Empty;

            if (!force && stored.Length > 0 && string.Equals(storedSig, signature, StringComparison.Ordinal))
            {
                return stored;
            }

            // 没有任何「你 / 你们」条目 → 摘要应为空（原文都删光了，摘要不能还留着旧话）。
            if (!all.Any(MemorySummaryText.IsSummarySource))
            {
                if (stored.Length > 0)
                {
                    await SaveAsync(string.Empty, signature, ct);
                }

                return string.Empty;
            }

            var request = new ChatRequest
            {
                Messages = new List<ChatMessage>
                {
                    new() { Role = "system", Content = MemorySummaryText.BuildPrompt(all) }
                },
                JsonMode = true,
                Ai = ai,
                MaxTokens = 1200
            };

            var upstream = await _proxy.ChatAsync(request, ct);
            if (!upstream.Success)
            {
                _logger.LogWarning("记忆摘要生成失败（{Code}），保留旧摘要", upstream.StatusCode);
                return stored;
            }

            var content = ExtractContent(upstream.Body);
            var summary = MemorySummaryText.ParseSummary(content);
            if (summary.Length == 0)
            {
                _logger.LogWarning("记忆摘要返回为空 / 无法解析，保留旧摘要");
                return stored;
            }

            await SaveAsync(summary, signature, ct);
            _logger.LogInformation("记忆摘要已更新：{Len} 字（条目 {Count} 条）", summary.Length, all.Count);
            return summary;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "记忆摘要生成异常，保留旧摘要");
            return await GetStoredAsync(CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SaveAsync(string summary, string signature, CancellationToken ct)
    {
        await _policy.SetAsync(PolicyKeys.AiMemorySummary, summary, PolicySource.Ai, "从记忆条目提炼的摘要", ct);
        await _policy.SetAsync(PolicyKeys.AiMemorySummarySignature, signature, PolicySource.Ai, "生成摘要时的条目签名", ct);
    }

    /// <summary>从 OpenAI 格式响应里取 content（同 AgentService / MemoryService 的做法）。</summary>
    private static string? ExtractContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            if (!choices[0].TryGetProperty("message", out var message)
                || !message.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return content.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
