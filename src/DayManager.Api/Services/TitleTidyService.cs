using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Planning;

namespace DayManager.Api.Services;

/// <summary>整理长标题的结果。</summary>
public sealed record TitleTidyOutcome(bool Ok, string? Error, List<TitleTidyProposal> Proposals);

/// <summary>
/// 「标题存量清理」：让 AI 把超过 20 字的旧标题拆成「短标题 + 备注」。
///
/// 【和对话里的 AI 改动有什么不同】
/// 它不写库、不进撤销批次，只产出一份"建议"；真正改不改由用户在界面上逐条点头。
/// 所以这里只是"调一次模型 + 把建议校验一遍"，不碰 ItemRepository。
///
/// 【为什么要校验】
/// 模型可能只把标题截短、把细节丢了；也可能改出一个 30 字的新标题。
/// 规则统一放在 Core 的 <see cref="TitleTidy.Accept"/> 里，这里只负责调模型和解析。
/// </summary>
public sealed class TitleTidyService
{
    private readonly AiProxy _proxy;
    private readonly ILogger<TitleTidyService> _logger;

    public TitleTidyService(AiProxy proxy, ILogger<TitleTidyService> logger)
    {
        _proxy = proxy;
        _logger = logger;
    }

    public async Task<TitleTidyOutcome> SuggestAsync(
        IReadOnlyList<TitleTidyItem> items,
        AiOverride? ai = null,
        CancellationToken ct = default)
    {
        var batch = items
            .Where(x => TitleTidy.IsTooLong(x.Title))
            .Take(TitleTidy.MaxBatch)
            .ToList();

        if (batch.Count == 0)
        {
            return new TitleTidyOutcome(true, null, new List<TitleTidyProposal>());
        }

        var request = new ChatRequest
        {
            Messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = BuildPrompt(batch) }
            },
            JsonMode = true,
            Ai = ai,
            MaxTokens = 2500
        };

        var upstream = await _proxy.ChatAsync(request, ct);

        if (!upstream.Success)
        {
            _logger.LogWarning("标题整理调用失败（{Code}）", upstream.StatusCode);
            return new TitleTidyOutcome(false, "AI 调用失败，没整理成", new List<TitleTidyProposal>());
        }

        var parsed = TryParse(upstream.Body);
        if (parsed is null)
        {
            _logger.LogWarning("标题整理返回无法解析的 JSON");
            return new TitleTidyOutcome(false, "AI 返回的内容看不懂，没整理成", new List<TitleTidyProposal>());
        }

        var proposals = new List<TitleTidyProposal>();

        foreach (var p in parsed)
        {
            if (Guid.TryParse(p.Id, out var id))
            {
                proposals.Add(new TitleTidyProposal(id, p.Title ?? string.Empty, p.Notes));
            }
        }

        var accepted = TitleTidy.Accept(batch, proposals);

        return new TitleTidyOutcome(true, null, accepted);
    }

    private static string BuildPrompt(IReadOnlyList<TitleTidyItem> batch)
    {
        var lines = batch.Select(x =>
            $"- id={x.Id} | 标题：{x.Title.Trim()}"
            + (string.IsNullOrWhiteSpace(x.Notes) ? " | 备注：（无）" : $" | 备注：{x.Notes.Trim()}"));

        return string.Join('\n', new[]
        {
            "你在帮一个人整理日程里**过长的标题**。下面每条标题都超过了 20 个字。",
            "把它们拆成「短标题 + 备注」，规则：",
            "- **新标题 ≤ 20 字**，一句话的动作，保留这件事的核心（做什么、对象）；",
            "- **把原标题里的细节搬进备注**：材料、步骤、链接、地点、时间要求、原话；",
            "  原来已有备注的，保留原备注并把细节接在后面（换行或分号隔开）；",
            "- **不许丢信息、不许新增没出现过的信息**；日期、数字、专有名词原样保留；",
            "- 实在拆不出更短又不丢信息的标题，就原样返回（id 照抄），不要硬截断；",
            "- 一个 id 只能给一条建议，id 必须原样照抄。",
            "",
            "【待整理】",
            string.Join('\n', lines),
            "",
            "严格输出 JSON：",
            "{\"proposals\":[{\"id\":\"上面那条的id\",\"title\":\"新的短标题\",\"notes\":\"搬进去的备注\"}]}"
        });
    }

    private static List<TitleTidyEntry>? TryParse(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);

            // 上游包一层 choices[0].message.content，content 里才是那个 JSON。
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var content = choices[0]
                    .GetProperty("message")
                    .GetProperty("content")
                    .GetString();

                if (!string.IsNullOrWhiteSpace(content))
                {
                    return JsonSerializer.Deserialize<TitleTidyEnvelope>(
                        content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.Proposals;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private sealed class TitleTidyEnvelope
    {
        public List<TitleTidyEntry>? Proposals { get; set; }
    }

    private sealed class TitleTidyEntry
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Notes { get; set; }
    }
}
