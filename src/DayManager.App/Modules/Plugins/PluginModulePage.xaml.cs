using System.Text.Json;
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Plugins;

namespace DayManager.App.Modules.Plugins;

/// <summary>
/// Phase 4 · P4-2：MAUI WebView L2 独立模块宿主页（同时支持正常挂载与 P4-3 只读预览模式）。
/// 通过原生 Navigating 协议桥接（dmbridge://）转发 JSON-RPC 2.0 请求，
/// 统一经 ApiClient + BackendGuard 发送（复用免代理连接、绝不向 WebView DOM/JS 暴露 X-DM-Token）。
/// </summary>
public partial class PluginModulePage : ContentPage
{
    private readonly PluginManifest _manifest;
    private readonly string _directoryPath;
    private readonly bool _isPreview;
    private readonly ApiClient _api;
    private readonly BackendGuard _guard;

    public PluginModulePage(
        PluginManifest manifest,
        string directoryPath,
        ApiClient api,
        BackendGuard guard,
        bool isPreview = false)
    {
        InitializeComponent();
        _manifest = manifest;
        _directoryPath = directoryPath;
        _api = api;
        _guard = guard;
        _isPreview = isPreview;

        Title = manifest.Ui?.NavTitle is { Length: > 0 } nav ? nav : manifest.Name;
        ModuleTitleLabel.Text = $"{manifest.Ui?.Icon ?? "🧩"} {Title}";
        PreviewBanner.IsVisible = isPreview;
        LoadEntryHtml();
    }

    private void LoadEntryHtml()
    {
        var relEntry = _manifest.Ui?.Entry ?? "ui/index.html";
        var fullPath = Path.Combine(_directoryPath, relEntry.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
        {
            ModuleWebView.Source = new HtmlWebViewSource
            {
                Html = $"<html><body style='font-family:sans-serif;padding:24px;'><h3>找不到入口文件</h3><p>{System.Net.WebUtility.HtmlEncode(relEntry)}</p></body></html>"
            };
            return;
        }

        var rawHtml = File.ReadAllText(fullPath);
        var csp = L2BridgeRules.BuildStrictCsp(_manifest.Permissions);

        // 通过原生宿主 Navigating 拦截 dmbridge:// 转发请求，绝不把 X-DM-Token 暴露给不可信插件 JS
        var sdkScript = $$"""
        <meta http-equiv="Content-Security-Policy" content="{{csp}}" />
        <script>
        (function() {
          let seq = 1;
          const pending = {};
          const queue = [];
          let pumping = false;
          function pump() {
            if (pumping || queue.length === 0) return;
            pumping = true;
            const payload = queue.shift();
            window.location.href = 'dmbridge://call?payload=' + encodeURIComponent(payload);
            setTimeout(() => { pumping = false; pump(); }, 10);
          }
          window.__dmBridgeDeliver = function(rawJson) {
            try {
              const data = typeof rawJson === 'string' ? JSON.parse(rawJson) : rawJson;
              const entry = pending[String(data.id)];
              if (!entry) return;
              delete pending[String(data.id)];
              if (data.error) entry.reject(new Error(data.error.message || 'Bridge 调用失败'));
              else entry.resolve(data.result);
            } catch (e) { /* ignore */ }
          };
          window.dayManager = {
            isPreview: {{(_isPreview ? "true" : "false")}},
            call(method, params) {
              return new Promise((resolve, reject) => {
                const id = String(seq++);
                pending[id] = { resolve, reject };
                queue.push(JSON.stringify({ jsonrpc: '2.0', id, method, params: params || {} }));
                pump();
              });
            }
          };
        })();
        </script>
        """;

        var injected = rawHtml.Contains("<head>", StringComparison.OrdinalIgnoreCase)
            ? rawHtml.Replace("<head>", "<head>\n" + sdkScript, StringComparison.OrdinalIgnoreCase)
            : sdkScript + "\n" + rawHtml;

        ModuleWebView.Source = new HtmlWebViewSource { Html = injected };
    }

    private void OnWebViewNavigating(object? sender, WebNavigatingEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Url) || !e.Url.StartsWith("dmbridge://call", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        e.Cancel = true;
        var idx = e.Url.IndexOf("payload=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return;
        var payloadJson = Uri.UnescapeDataString(e.Url[(idx + "payload=".Length)..]);
        _ = ForwardBridgeCallAsync(payloadJson);
    }

    private async Task ForwardBridgeCallAsync(string payloadJson)
    {
        string responseJson;
        try
        {
            var ready = await _guard.EnsureAsync();
            if (!ready.Ok)
            {
                responseJson = BuildErrorJson(payloadJson, $"后端未就绪：{ready.ErrorMessage}");
            }
            else
            {
                responseJson = await _api.SendL2BridgeAsync(_manifest.Id, payloadJson, _isPreview);
            }
        }
        catch (Exception ex)
        {
            responseJson = BuildErrorJson(payloadJson, $"宿主连接失败：{ex.Message}");
        }

        var escaped = JsonSerializer.Serialize(responseJson);
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            try
            {
                await ModuleWebView.EvaluateJavaScriptAsync($"window.__dmBridgeDeliver({escaped});");
            }
            catch
            {
                // 页面可能已关闭
            }
        });
    }

    private static string BuildErrorJson(string payloadJson, string message)
    {
        var id = "1";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("id", out var idProp))
            {
                id = idProp.ToString();
            }
        }
        catch
        {
            // fallback id
        }

        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code = -32000, message }
        });
    }

    private async void OnBackClicked(object? sender, EventArgs e)
    {
        if (Navigation.ModalStack.Count > 0)
        {
            await Navigation.PopModalAsync();
        }
    }

    private void OnRefreshClicked(object? sender, EventArgs e) => LoadEntryHtml();

    private async void OnPermissionsClicked(object? sender, EventArgs e)
    {
        var summary = PluginValidator.BuildPermissionsSummary(_manifest);
        await DisplayAlertAsync($"{_manifest.Name} · 权限说明", $"{summary}\n\n{PluginValidator.LocalTrustNotice}", "关闭");
    }
}
