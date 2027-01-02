using System.Text.Json;
using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Plugins;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Achievements;
using DayManager.Data.Modules.Memory;
using DayManager.Data.Modules.Plugins;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Phase 4（P4-1 L2 规范与 Bridge + P4-2 WebView 宿主与极简课表 + P4-3 双通道写扩展审查 + P4-4 双模型分层路由）验收测试。
/// </summary>
internal static class Phase4Checks
{
    public static void Run(Action<string, bool, string?> check)
    {
        var repoRoot = FindRepoRoot();
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-p4-{Guid.NewGuid():N}.db");
        var tempPluginsRoot = Path.Combine(Path.GetTempPath(), $"dm-p4-plugins-{Guid.NewGuid():N}");
        var tempCredsRoot = Path.Combine(Path.GetTempPath(), $"dm-p4-creds-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(tempPluginsRoot);
            Directory.CreateDirectory(tempCredsRoot);

            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext()) { db.Database.Migrate(); }

            var policy = new PolicyRepository(factory);
            var items = new ItemRepository(factory);
            var memories = new MemoryRepository(factory);
            var achievements = new AchievementRepository(factory);
            var logs = new ActionLogRepository(factory);
            var stateStore = new PluginStateStore(policy);
            var credStore = new PluginCredentialStore(tempCredsRoot);
            var registry = ToolRegistry.CreateCore();

            // ==================== P4-1：声明式卡片 + CSP + JSON-RPC Bridge 权限与留痕 ====================
            var card = DeclarativeCardParser.TryParse("""
            {
              "title": "<b>今日作业</b>",
              "subtitle": "来自云邮",
              "rows": [{ "label": "计网", "value": "<script>alert(1)</script>实验三" }],
              "tags": ["只读"],
              "actions": [
                { "label": "排进今晚", "action_type": "send_prompt", "payload": "帮我把实验三排到今晚" },
                { "label": "越权动作", "action_type": "set_persona", "payload": "hack" }
              ]
            }
            """);
            check("P4-1.1 声明式 JSON 卡片安全解析：清洗 HTML/script 标签并过滤 L4 越权按钮",
                card is not null
                && card.Title == "今日作业"
                && !card.Rows[0].Value.Contains("<script>")
                && card.Actions.Count == 1 && card.Actions[0].Label == "排进今晚",
                null);

            var csp = L2BridgeRules.BuildStrictCsp(new PluginPermissions { NetworkDomains = new() { "ucloud.bupt.edu.cn" } });
            check("P4-1.2 WebView 严格 CSP 仅放行自身资源与白名单域名，禁止 frame 嵌套与 object",
                csp.Contains("default-src 'self' data:") && csp.Contains("https://ucloud.bupt.edu.cn") && csp.Contains("object-src 'none'"),
                csp);

            // 复制内置标杆 L2 扩展 simple-timetable 到临时目录 + 新建一个有写入权限的 L2 扩展
            CopyDir(Path.Combine(repoRoot, "plugins", "simple-timetable"), Path.Combine(tempPluginsRoot, "simple-timetable"));
            var writerDir = Path.Combine(tempPluginsRoot, "l2-writer");
            Directory.CreateDirectory(Path.Combine(writerDir, "ui"));
            File.WriteAllText(Path.Combine(writerDir, "plugin.json"), """
            {
              "id": "l2-writer",
              "name": "L2 写入测试",
              "version": "1.0.0",
              "tier": "L2",
              "run_location": "local",
              "ui": { "entry": "ui/index.html", "nav_title": "写入测试" },
              "permissions": { "network_domains": [], "core_data_read": ["items"], "core_data_write": ["items"], "requires_credentials": [] },
              "tools": []
            }
            """);
            File.WriteAllText(Path.Combine(writerDir, "ui", "index.html"), "<html><body>ok</body></html>");

            var host = new PluginHostService(registry, stateStore, credStore, logs, NullLogger<PluginHostService>.Instance, tempPluginsRoot);
            host.ReloadAsync().GetAwaiter().GetResult();
            host.SetEnabledAsync("simple-timetable", true, approvePermissions: true).GetAwaiter().GetResult();
            host.SetEnabledAsync("l2-writer", true, approvePermissions: true).GetAwaiter().GetResult();

            var bridge = new L2BridgeDispatcher(host, items, memories, achievements, policy, logs);

            // 1) simple-timetable 只读读取 items.list 与 theme.current 成功；越权调用 items.create 与 L4 set_persona 被拦截
            var readOk = bridge.DispatchAsync("simple-timetable", new L2BridgeRequest { Id = "1", Method = "items.list" }).GetAwaiter().GetResult();
            var themeOk = bridge.DispatchAsync("simple-timetable", new L2BridgeRequest { Id = "2", Method = "theme.current" }).GetAwaiter().GetResult();
            var writeDenied = bridge.DispatchAsync("simple-timetable", new L2BridgeRequest
            {
                Id = "3",
                Method = "items.create",
                Params = JsonDocument.Parse("""{"title":"越权写入"}""").RootElement
            }).GetAwaiter().GetResult();
            var l4Denied = bridge.DispatchAsync("l2-writer", new L2BridgeRequest { Id = "4", Method = "set_persona" }).GetAwaiter().GetResult();

            check("P4-1.3 & P4-2.1 标杆 L2 极简课表可通过 Bridge 只读同步日程/主题；越权写入与 L4 底线均被 -32003 拦截",
                readOk.Error is null && themeOk.Error is null
                && writeDenied.Error is { Code: -32003 }
                && l4Denied.Error is { Code: -32003 },
                $"writeErr={writeDenied.Error?.Message}, l4Err={l4Denied.Error?.Message}");

            // 2) 合法写入核心数据进入 ActionLog 并可整批撤回
            var writeOk = bridge.DispatchAsync("l2-writer", new L2BridgeRequest
            {
                Id = "5",
                Method = "items.create",
                Params = JsonDocument.Parse("""{"title":"L2 模块新建任务"}""").RootElement
            }).GetAwaiter().GetResult();
            var writeJson = JsonSerializer.SerializeToElement(writeOk.Result);
            var createdItemId = writeJson.GetProperty("id").GetGuid();
            var createdBatchId = writeJson.GetProperty("batchId").GetGuid();
            var undoRes = logs.UndoBatchAsync(createdBatchId, force: true).GetAwaiter().GetResult();
            check("P4-1.4 L2 扩展经授权通过 Bridge 写入核心数据自动进 ActionLog 并可整批撤回",
                writeOk.Error is null && undoRes.Success && items.GetByIdAsync(createdItemId).GetAwaiter().GetResult() is null,
                undoRes.Message);

            // 3) 预览模式强制只读拦截：即使扩展声明了 core_data_write:["items"]，预览态仍拒绝写入
            var previewWriteBlocked = bridge.DispatchAsync("l2-writer", new L2BridgeRequest
            {
                Id = "6",
                Method = "items.create",
                Params = JsonDocument.Parse("""{"title":"预览态偷写"}""").RootElement
            }, isPreviewMode: true).GetAwaiter().GetResult();
            check("P4-3.1 L2 [预览界面] 预览模式强制只读：即使声明了写权限也拒绝写核心数据",
                previewWriteBlocked.Error is { Code: -32003 } && previewWriteBlocked.Error.Message.Contains("只读预览"),
                previewWriteBlocked.Error?.Message);

            // ==================== P4-2：标杆 L2 目录与 MAUI WebView 宿主页存在 ====================
            var modulePageCs = File.ReadAllText(Path.Combine(repoRoot, "src", "DayManager.App", "Modules", "Plugins", "PluginModulePage.xaml.cs"));
            check("P4-2.2 标杆 L2 目录 plugins/simple-timetable/ 与 MAUI WebView 宿主页（含 JSON-RPC SDK 与 CSP 注入）就绪",
                File.Exists(Path.Combine(repoRoot, "plugins", "simple-timetable", "plugin.json"))
                && File.Exists(Path.Combine(repoRoot, "plugins", "simple-timetable", "ui", "index.html"))
                && modulePageCs.Contains("window.dayManager")
                && modulePageCs.Contains("Content-Security-Policy"),
                null);

            // ==================== P4-3：双通道写扩展闭环（AI 生成自修 + 外部 .inbox/ 投放 + 未审查绝不挂载） ====================
            var draftSvc = new PluginDraftService(
                host,
                new AiProxy(new P4HttpClientFactory(), new P4OptionsMonitor<DayManager.Api.Options.AiOptions>(new()), NullLogger<AiProxy>.Instance),
                NullLogger<PluginDraftService>.Instance);

            // 通道 A：第 1 轮故意漏写 permissions → 自动校验失败 → 第 2 轮自修通过
            var aiCalls = 0;
            var genRes = draftSvc.GenerateDraftWithAiAsync(
                "帮我做一个极简倒数日 L2 模块",
                customInvoker: (_, _) =>
                {
                    aiCalls++;
                    if (aiCalls == 1)
                    {
                        return Task.FromResult<string?>("""
                        {
                          "id": "ai-countdown",
                          "files": {
                            "plugin.json": "{\"id\":\"ai-countdown\",\"name\":\"倒数日\",\"tier\":\"L2\",\"run_location\":\"local\",\"ui\":{\"entry\":\"ui/index.html\",\"nav_title\":\"倒数日\"}}",
                            "ui/index.html": "<html><body>countdown</body></html>"
                          }
                        }
                        """);
                    }

                    return Task.FromResult<string?>("""
                    {
                      "id": "ai-countdown",
                      "files": {
                        "plugin.json": "{\"id\":\"ai-countdown\",\"name\":\"倒数日\",\"version\":\"1.0.0\",\"tier\":\"L2\",\"run_location\":\"local\",\"ui\":{\"entry\":\"ui/index.html\",\"nav_title\":\"倒数日\"},\"permissions\":{\"network_domains\":[],\"core_data_read\":[\"items\"],\"core_data_write\":[],\"requires_credentials\":[]},\"tools\":[]}",
                        "ui/index.html": "<html><body>countdown</body></html>"
                      }
                    }
                    """);
                }).GetAwaiter().GetResult();

            // 通道 B：外部编程 Agent 投放至 plugins/.inbox/ext-agent-demo/
            var inboxDir = Path.Combine(draftSvc.InboxRoot, "ext-agent-demo");
            Directory.CreateDirectory(Path.Combine(inboxDir, "ui"));
            File.WriteAllText(Path.Combine(inboxDir, "plugin.json"), """
            {
              "id": "ext-agent-demo",
              "name": "外部 Agent 看板",
              "version": "1.0.0",
              "tier": "L2",
              "run_location": "local",
              "ui": { "entry": "ui/index.html", "nav_title": "看板" },
              "permissions": { "network_domains": [], "core_data_read": ["items"], "core_data_write": [], "requires_credentials": [] },
              "tools": []
            }
            """);
            File.WriteAllText(Path.Combine(inboxDir, "ui", "index.html"), "<html><body>board</body></html>");

            var pending = draftSvc.ScanPendingDraftsAsync().GetAwaiter().GetResult();
            check("P4-3.2 双通道草稿闭环：AI 生成自动自修 1 轮通过 + 外部 .inbox/ 扫描入队，未人工点头前绝不挂入正式宿主",
                genRes.Ok && genRes.RepairRoundsUsed == 1
                && pending.Count == 2
                && host.Find("ai-countdown") is null
                && host.Find("ext-agent-demo") is null,
                $"repairs={genRes.RepairRoundsUsed}, pending={pending.Count}");

            // 人类点击 [安装并启用] ai-countdown；点击 [放弃] ext-agent-demo
            var (approveOk, _) = draftSvc.ApproveAndInstallDraftAsync("ai-countdown").GetAwaiter().GetResult();
            var discardOk = draftSvc.DiscardDraft("ext-agent-demo");
            check("P4-3.3 人工 [安装并启用] 热生效、[放弃] 彻底清理草稿目录",
                approveOk && host.Find("ai-countdown")?.Enabled == true
                && discardOk && !Directory.Exists(inboxDir),
                null);

            // ==================== P4-4：双模型按需分层路由 ====================
            var daily = new ModelEndpointConfig("https://api.deepseek.com", "sk-daily", "deepseek-flash");
            var fallback = ModelRouter.Resolve(AiModelRole.StrongReasoning, daily, null);
            var strongCfg = new ModelEndpointConfig(null, null, "deepseek-v4-pro");
            var fastPick = ModelRouter.Resolve(AiModelRole.FastDaily, daily, strongCfg);
            var strongPick = ModelRouter.Resolve(AiModelRole.StrongReasoning, daily, strongCfg);
            check("P4-4 双模型分层路由：未配强模型自动回退日常模型；配置后日常走快模型、写扩展走强推理模型",
                fallback.Model == "deepseek-flash"
                && fastPick.Model == "deepseek-flash"
                && strongPick.Model == "deepseek-v4-pro"
                && strongPick.ApiKey == "sk-daily",
                $"fast={fastPick.Model}, strong={strongPick.Model}");
        }
        finally
        {
            try { File.Delete(dbFile); } catch { }
            try { Directory.Delete(tempPluginsRoot, recursive: true); } catch { }
            try { Directory.Delete(tempCredsRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
        {
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }

        foreach (var sub in Directory.GetDirectories(src))
        {
            CopyDir(sub, Path.Combine(dst, Path.GetFileName(sub)));
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DayManager.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private sealed class P4HttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class P4OptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
