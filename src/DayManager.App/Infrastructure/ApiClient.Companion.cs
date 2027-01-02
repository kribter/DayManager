using System.Net.Http.Json;
using System.Text.Json;
using DayManager.Core.Modules.Proactive;

namespace DayManager.App.Infrastructure;

/// <summary>Phase 1.5：后端唤醒流水线与周日回顾的返回 DTO。</summary>
public sealed record WakeupClientResult(
    bool Ok,
    string Decision,
    string Message,
    bool UsedFallbackTemplate,
    bool QueuedForDnd,
    bool CircuitTripped,
    string? Error = null);

public sealed record SundayReviewClientResult(
    bool Ok,
    bool Triggered,
    int FootprintsAdded,
    string SummaryText,
    string? Error = null);

/// <summary>ApiClient 的生活搭子主动能力扩展（Phase 1.5 · W1）。</summary>
public sealed partial class ApiClient
{
    public async Task<WakeupClientResult> WakeupAsync(
        IReadOnlyList<WakeupCandidate> candidates,
        bool flushDndOnly = false,
        CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/proactive/wakeup"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                req.Headers.Add(TokenHeader, _settings.Token);
            }
            req.Content = JsonContent.Create(new
            {
                candidates,
                ai = AiPayload(),
                flushDndOnly
            }, options: JsonOpts);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new WakeupClientResult(false, "silent", string.Empty, false, false, false,
                    $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new WakeupClientResult(
                Ok: true,
                Decision: root.TryGetProperty("decision", out var d) ? d.GetString() ?? "silent" : "silent",
                Message: root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty,
                UsedFallbackTemplate: root.TryGetProperty("usedFallbackTemplate", out var f) && f.GetBoolean(),
                QueuedForDnd: root.TryGetProperty("queuedForDnd", out var q) && q.GetBoolean(),
                CircuitTripped: root.TryGetProperty("circuitTripped", out var c) && c.GetBoolean());
        }
        catch (Exception ex)
        {
            return new WakeupClientResult(false, "silent", string.Empty, false, false, false, ex.Message);
        }
    }

    public async Task<WakeupClientResult> RunPrecheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/proactive/precheck"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                req.Headers.Add(TokenHeader, _settings.Token);
            }
            req.Content = JsonContent.Create(new { ai = AiPayload() }, options: JsonOpts);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new WakeupClientResult(false, "silent", string.Empty, false, false, false,
                    $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new WakeupClientResult(
                Ok: true,
                Decision: root.TryGetProperty("decision", out var d) ? d.GetString() ?? "silent" : "silent",
                Message: root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty,
                UsedFallbackTemplate: root.TryGetProperty("usedFallbackTemplate", out var f) && f.GetBoolean(),
                QueuedForDnd: root.TryGetProperty("queuedForDnd", out var q) && q.GetBoolean(),
                CircuitTripped: root.TryGetProperty("circuitTripped", out var c) && c.GetBoolean());
        }
        catch (Exception ex)
        {
            return new WakeupClientResult(false, "silent", string.Empty, false, false, false, ex.Message);
        }
    }

    public async Task<SundayReviewClientResult> RunSundayReviewAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/proactive/sunday-review"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                req.Headers.Add(TokenHeader, _settings.Token);
            }
            req.Content = JsonContent.Create(new { }, options: JsonOpts);

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new SundayReviewClientResult(false, false, 0, string.Empty, $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new SundayReviewClientResult(
                Ok: true,
                Triggered: root.TryGetProperty("triggered", out var t) && t.GetBoolean(),
                FootprintsAdded: root.TryGetProperty("footprintsAdded", out var n) ? n.GetInt32() : 0,
                SummaryText: root.TryGetProperty("summaryText", out var s) ? s.GetString() ?? string.Empty : string.Empty);
        }
        catch (Exception ex)
        {
            return new SundayReviewClientResult(false, false, 0, string.Empty, ex.Message);
        }
    }
}
