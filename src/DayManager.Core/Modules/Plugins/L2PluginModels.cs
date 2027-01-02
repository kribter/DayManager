using System.Text.Json;
using System.Text.Json.Serialization;
using DayManager.Core.Modules.Chat;

namespace DayManager.Core.Modules.Plugins;

/// <summary>L2 WebView 独立模块在 plugin.json 中的 UI 声明（对齐 MCP Apps）。</summary>
public sealed class PluginUiDecl
{
    [JsonPropertyName("entry")]
    public string Entry { get; set; } = "ui/index.html";

    [JsonPropertyName("nav_title")]
    public string NavTitle { get; set; } = string.Empty;

    [JsonPropertyName("icon")]
    public string? Icon { get; set; }
}

/// <summary>P4-1 形态 A：声明式 JSON 对话交互卡片（纯原生渲染，零脚本注入）。</summary>
public sealed class DeclarativeCardRow
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public sealed class DeclarativeCardAction
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("action_type")]
    public string ActionType { get; set; } = "send_prompt"; // send_prompt / invoke_tool / open_url

    [JsonPropertyName("payload")]
    public string? Payload { get; set; }
}

public sealed class DeclarativeCardPayload
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("subtitle")]
    public string? Subtitle { get; set; }

    [JsonPropertyName("rows")]
    public List<DeclarativeCardRow> Rows { get; set; } = new();

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    [JsonPropertyName("actions")]
    public List<DeclarativeCardAction> Actions { get; set; } = new();
}

/// <summary>声明式卡片安全解析器（纯文本清洗，拒绝任何 script/HTML 注入）。</summary>
public static class DeclarativeCardParser
{
    public static DeclarativeCardPayload? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var card = JsonSerializer.Deserialize<DeclarativeCardPayload>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (card is null || string.IsNullOrWhiteSpace(card.Title)) return null;

            card.Title = StripTags(card.Title);
            card.Subtitle = card.Subtitle is null ? null : StripTags(card.Subtitle);
            card.Rows ??= new List<DeclarativeCardRow>();
            card.Tags ??= new List<string>();
            card.Actions ??= new List<DeclarativeCardAction>();

            foreach (var r in card.Rows)
            {
                r.Label = StripTags(r.Label ?? string.Empty);
                r.Value = StripTags(r.Value ?? string.Empty);
            }

            card.Tags = card.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(StripTags)
                .Where(t => t.Length > 0)
                .ToList();

            // 过滤触及 L4 禁区的按钮动作并清洗文本
            card.Actions = card.Actions
                .Where(a => a is not null
                            && !string.IsNullOrWhiteSpace(a.Label)
                            && !ToolRegistry.IsSafetyFloorBlocked(a.ActionType, a.Payload))
                .Select(a =>
                {
                    a.Label = StripTags(a.Label);
                    return a;
                })
                .Where(a => a.Label.Length > 0)
                .ToList();

            return card;
        }
        catch
        {
            return null;
        }
    }

    private static string StripTags(string raw) =>
        System.Text.RegularExpressions.Regex.Replace(raw, "<.*?>", string.Empty).Trim();
}

/// <summary>JSON-RPC 2.0 Bridge 请求与响应模型（对齐 MCP Apps postMessage 规范）。</summary>
public sealed class L2BridgeRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("id")]
    public string Id { get; set; } = "1";

    [JsonPropertyName("method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }
}

public sealed class L2BridgeError
{
    [JsonPropertyName("code")]
    public int Code { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class L2BridgeResponse
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; set; } = "2.0";

    [JsonPropertyName("id")]
    public string Id { get; set; } = "1";

    [JsonPropertyName("result")]
    public object? Result { get; set; }

    [JsonPropertyName("error")]
    public L2BridgeError? Error { get; set; }

    public static L2BridgeResponse Ok(string id, object? result) => new() { Id = id, Result = result };
    public static L2BridgeResponse Fail(string id, int code, string message) => new() { Id = id, Error = new L2BridgeError { Code = code, Message = message } };
}

public sealed record L2BridgeAuthDecision(bool Allowed, string? Reason = null);

/// <summary>
/// L2 WebView JSON-RPC Bridge 权限与 CSP 安全纯规则（Phase 4 · P4-1）：
/// - 预览模式严格只读（禁止一切写核心数据方法）；
/// - 严格按 core_data_read[] / core_data_write[] 放行；
/// - 永久拦截 L4 安全底线；
/// - 生成严格 CSP，仅放行自身资源与白名单 network_domains[]。
/// </summary>
public static class L2BridgeRules
{
    private static readonly Dictionary<string, (string Scope, bool IsWrite)> MethodScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["theme.current"] = ("*", false),
        ["items.list"] = ("items", false),
        ["items.create"] = ("items", true),
        ["memories.list"] = ("memories", false),
        ["footprints.list"] = ("achievements", false),
        ["footprints.add"] = ("achievements", true),
        ["plugin.invoke_tool"] = ("self_tool", false)
    };

    public static L2BridgeAuthDecision EvaluatePermission(
        string method,
        PluginPermissions? permissions,
        bool isPreviewMode)
    {
        var clean = (method ?? string.Empty).Trim();
        if (clean.Length == 0)
        {
            return new L2BridgeAuthDecision(false, "方法名不能为空。");
        }

        if (ToolRegistry.IsSafetyFloorBlocked(clean))
        {
            return new L2BridgeAuthDecision(false, $"方法「{clean}」触及 L4 安全底线，永久禁止。");
        }

        if (!MethodScopes.TryGetValue(clean, out var meta))
        {
            return new L2BridgeAuthDecision(false, $"不支持的 Bridge 方法：{clean}");
        }

        if (meta.Scope == "*" || meta.Scope == "self_tool")
        {
            return new L2BridgeAuthDecision(true);
        }

        if (meta.IsWrite && isPreviewMode)
        {
            return new L2BridgeAuthDecision(false, "当前处于只读预览模式，禁止写入核心数据。");
        }

        var p = permissions ?? new PluginPermissions();
        if (meta.IsWrite)
        {
            var ok = p.CoreDataWrite.Any(w => string.Equals(w, meta.Scope, StringComparison.OrdinalIgnoreCase));
            return ok
                ? new L2BridgeAuthDecision(true)
                : new L2BridgeAuthDecision(false, $"越权拦截：扩展未声明 core_data_write[\"{meta.Scope}\"] 权限。");
        }

        var readOk = p.CoreDataRead.Any(r => string.Equals(r, meta.Scope, StringComparison.OrdinalIgnoreCase));
        return readOk
            ? new L2BridgeAuthDecision(true)
            : new L2BridgeAuthDecision(false, $"越权拦截：扩展未声明 core_data_read[\"{meta.Scope}\"] 权限。");
    }

    public static string BuildStrictCsp(PluginPermissions? permissions)
    {
        var safeDomains = (permissions?.NetworkDomains ?? new List<string>())
            .Select(d => (d ?? string.Empty).Trim())
            .Where(d => d.Length > 0
                        && !d.Any(c => char.IsWhiteSpace(c) || c is ';' or '"' or '\'' or '<' or '>'))
            .Select(d => d.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || d.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? d
                : $"https://{d}")
            .ToList();

        var connectSrc = safeDomains.Count == 0
            ? "'self'"
            : "'self' " + string.Join(" ", safeDomains);

        return $"default-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src {connectSrc}; object-src 'none'; frame-ancestors 'none';";
    }
}
