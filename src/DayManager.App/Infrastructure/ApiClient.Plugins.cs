using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DayManager.Core.Modules.Plugins;

namespace DayManager.App.Infrastructure;

public sealed record PluginApiItemDto(
    string Id,
    string Name,
    string Version,
    string Tier,
    string Runtime,
    string RunLocation,
    bool Enabled,
    bool NeedsReapproval,
    string? StatusNote,
    string PermissionsSummary,
    string DirectoryPath,
    PluginManifest? Manifest,
    List<string> RequiresCredentials);

public sealed record PluginApiListResponse(
    bool Ok,
    string TrustNotice,
    string PluginsRoot,
    List<PluginApiItemDto> Items,
    string? Error = null);

public sealed record PluginValidateApiResult(
    bool Ok,
    bool Valid,
    string PermissionsSummary,
    string DryRunOutput,
    List<string> Errors,
    string? Error = null);

public sealed record PluginDraftApiItemDto(
    string DraftId,
    string SourceChannel,
    string DirectoryPath,
    PluginManifest? Manifest,
    bool Valid,
    string PermissionsSummary,
    string DryRunOutput,
    List<string> Errors,
    string CodeSummary);

public sealed record PluginDraftListApiResponse(
    bool Ok,
    string TrustNotice,
    string InboxRoot,
    List<PluginDraftApiItemDto> Items,
    string? Error = null);

public sealed record PluginActionApiResult(
    bool Ok,
    string Message,
    int RepairRoundsUsed = 0);

/// <summary>
/// ApiClient 的扩展宿主管理分部（唯一真相源收口到后端 PluginHostService / PluginDraftService，
/// 全部复用免代理 _http 与统一 X-DM-Token / 错误翻译）。
/// </summary>
public sealed partial class ApiClient
{
    private void AttachAuth(HttpRequestMessage req)
    {
        if (!string.IsNullOrWhiteSpace(_settings.Token))
        {
            req.Headers.Add(TokenHeader, _settings.Token);
        }
    }

    public async Task<PluginApiListResponse> GetPluginsAsync(bool reload = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BuildUrl($"/api/plugins{(reload ? "?reload=true" : string.Empty)}"));
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new PluginApiListResponse(false, PluginValidator.LocalTrustNotice, string.Empty, new(), ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var items = root.TryGetProperty("items", out var itemsElem)
                ? JsonSerializer.Deserialize<List<PluginApiItemDto>>(itemsElem.GetRawText(), ReadOpts) ?? new()
                : new();
            return new PluginApiListResponse(
                true,
                root.TryGetProperty("trustNotice", out var tn) ? tn.GetString() ?? PluginValidator.LocalTrustNotice : PluginValidator.LocalTrustNotice,
                root.TryGetProperty("pluginsRoot", out var pr) ? pr.GetString() ?? string.Empty : string.Empty,
                items);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new PluginApiListResponse(false, PluginValidator.LocalTrustNotice, string.Empty, new(), ex.Message);
        }
    }

    public async Task<PluginValidateApiResult> ValidatePluginAsync(string directoryPath, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/plugins/validate"))
            {
                Content = JsonContent.Create(new { directoryPath }, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new PluginValidateApiResult(false, false, string.Empty, string.Empty, new(), ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var errs = root.TryGetProperty("errors", out var e)
                ? JsonSerializer.Deserialize<List<string>>(e.GetRawText(), ReadOpts) ?? new()
                : new();
            return new PluginValidateApiResult(
                true,
                root.TryGetProperty("valid", out var v) && v.GetBoolean(),
                root.TryGetProperty("permissions_summary", out var ps) ? ps.GetString() ?? string.Empty : string.Empty,
                root.TryGetProperty("dry_run_output", out var dro) ? dro.GetString() ?? string.Empty : string.Empty,
                errs);
        }
        catch (Exception ex)
        {
            return new PluginValidateApiResult(false, false, string.Empty, string.Empty, new(), ex.Message);
        }
    }

    public async Task<PluginActionApiResult> InstallLocalPluginAsync(string directoryPath, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/plugins/install"))
            {
                Content = JsonContent.Create(new { directoryPath }, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            return new PluginActionApiResult(true, ExtractString(body, "message") ?? "已安装并启用扩展。");
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginActionApiResult> SetPluginEnabledAsync(string id, bool enabled, bool approvePermissions = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl($"/api/plugins/{Uri.EscapeDataString(id)}/enable"))
            {
                Content = JsonContent.Create(new { enabled, approvePermissions }, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? new PluginActionApiResult(true, enabled ? "已开启" : "已停用")
                : new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginActionApiResult> SavePluginCredentialsAsync(string id, Dictionary<string, string> credentials, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl($"/api/plugins/{Uri.EscapeDataString(id)}/credentials"))
            {
                Content = JsonContent.Create(new { credentials }, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? new PluginActionApiResult(true, "已加密保存独立凭据。")
                : new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginActionApiResult> UninstallPluginAsync(string id, bool deleteFiles = true, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, BuildUrl($"/api/plugins/{Uri.EscapeDataString(id)}?deleteFiles={(deleteFiles ? "true" : "false")}"));
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? new PluginActionApiResult(true, "已彻底卸载扩展并清理凭据。")
                : new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginDraftListApiResponse> GetPluginDraftsAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/api/plugins/drafts"));
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new PluginDraftListApiResponse(false, PluginValidator.LocalTrustNotice, string.Empty, new(), ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var items = root.TryGetProperty("items", out var elem)
                ? JsonSerializer.Deserialize<List<PluginDraftApiItemDto>>(elem.GetRawText(), ReadOpts) ?? new()
                : new();
            return new PluginDraftListApiResponse(
                true,
                root.TryGetProperty("trustNotice", out var tn) ? tn.GetString() ?? PluginValidator.LocalTrustNotice : PluginValidator.LocalTrustNotice,
                root.TryGetProperty("inboxRoot", out var ir) ? ir.GetString() ?? string.Empty : string.Empty,
                items);
        }
        catch (Exception ex)
        {
            return new PluginDraftListApiResponse(false, PluginValidator.LocalTrustNotice, string.Empty, new(), ex.Message);
        }
    }

    public async Task<PluginActionApiResult> GeneratePluginDraftAsync(string requirement, object? aiOverride = null, CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/plugins/drafts/generate"))
            {
                Content = JsonContent.Create(new { requirement, ai = aiOverride }, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return new PluginActionApiResult(false, ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
            var repairs = root.TryGetProperty("repairRoundsUsed", out var repProp) ? repProp.GetInt32() : 0;
            var err = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
            return new PluginActionApiResult(ok, ok ? $"扩展草稿已生成并通过校验（自修 {repairs} 轮）。" : (err ?? "生成未通过校验。"), repairs);
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginActionApiResult> ApprovePluginDraftAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl($"/api/plugins/drafts/{Uri.EscapeDataString(id)}/approve"));
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? new PluginActionApiResult(true, ExtractString(body, "message") ?? "已安装并启用。")
                : new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<PluginActionApiResult> DiscardPluginDraftAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, BuildUrl($"/api/plugins/drafts/{Uri.EscapeDataString(id)}"));
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode
                ? new PluginActionApiResult(true, "已放弃并清理草稿。")
                : new PluginActionApiResult(false, ExtractErrorMessage(body) ?? ExplainStatus((int)resp.StatusCode, body, _settings.Token));
        }
        catch (Exception ex)
        {
            return new PluginActionApiResult(false, ex.Message);
        }
    }

    public async Task<string> SendL2BridgeAsync(string pluginId, string payloadJson, bool isPreview, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl($"/api/plugins/{Uri.EscapeDataString(pluginId)}/bridge?isPreview={(isPreview ? "true" : "false")}"))
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        AttachAuth(req);
        using var resp = await _http.SendAsync(req, timeoutCts.Token);
        var body = await resp.Content.ReadAsStringAsync(timeoutCts.Token);
        if (!resp.IsSuccessStatusCode && string.IsNullOrWhiteSpace(body))
        {
            return JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "1", error = new { code = -32000, message = $"后端返回 HTTP {(int)resp.StatusCode}" } });
        }

        return body;
    }

    private static string? ExtractString(string json, string propName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(propName, out var p) ? p.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractErrorMessage(string json) => ExtractString(json, "error");
}
