using DayManager.Api.Modules.Chat;
using DayManager.Api.Modules.Plugins;
using DayManager.Api.Modules.Proactive;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;
using DayManager.Core.Modules.Proactive;
using DayManager.Data;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Plugins;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Schedule;
using DayManager.Data.Modules.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Phase 2（P2-1 L1 热加载宿主 + P2-2 0-token 预检 + P2-3 北邮云邮标杆扩展 + P2-4 L3 主题包 + P2-5 管理页与校验试跑）验收测试。
/// </summary>
internal static class Phase2Checks
{
    public static void Run(Action<string, bool, string?> check)
    {
        var repoRoot = FindRepoRoot();
        var dbFile = Path.Combine(Path.GetTempPath(), $"dm-p2-{Guid.NewGuid():N}.db");
        var tempPluginsRoot = Path.Combine(Path.GetTempPath(), $"dm-p2-plugins-{Guid.NewGuid():N}");
        var tempCredsRoot = Path.Combine(Path.GetTempPath(), $"dm-p2-creds-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(tempPluginsRoot);
            Directory.CreateDirectory(tempCredsRoot);

            var factory = new TestFactory(dbFile);
            using (var db = factory.CreateDbContext()) { db.Database.Migrate(); }

            var policy = new PolicyRepository(factory);
            var promises = new PromiseRepository(factory);
            var chatRepo = new ChatRepository(factory);
            var logs = new ActionLogRepository(factory);
            var items = new ItemRepository(factory);
            var stateStore = new PluginStateStore(policy);
            var credStore = new PluginCredentialStore(tempCredsRoot);
            var registry = ToolRegistry.CreateCore();

            // ==================== P2-1：PLUGIN_SPEC + 双运行时热加载 + 权限升级 + 凭据隔离 ====================
            check("P2-1.1 仓库存在 PLUGIN_SPEC.md 与独立目录标杆扩展 plugins/bupt-yunyou/",
                File.Exists(Path.Combine(repoRoot, "docs", "PLUGIN_SPEC.md"))
                && File.Exists(Path.Combine(repoRoot, "plugins", "bupt-yunyou", "plugin.json"))
                && File.Exists(Path.Combine(repoRoot, "plugins", "bupt-yunyou", "main.py")),
                null);

            // 复制北邮云邮扩展到临时 plugins 目录 + 新建一个 MCP stdio 测试扩展
            CopyDir(Path.Combine(repoRoot, "plugins", "bupt-yunyou"), Path.Combine(tempPluginsRoot, "bupt-yunyou"));
            var mcpDir = Path.Combine(tempPluginsRoot, "mcp-echo");
            Directory.CreateDirectory(mcpDir);
            File.WriteAllText(Path.Combine(mcpDir, "plugin.json"), """
            {
              "id": "mcp-echo",
              "name": "MCP Echo 测试",
              "version": "1.0.0",
              "tier": "L1",
              "runtime": "mcp_stdio",
              "run_location": "local",
              "command": "python",
              "args": ["server.py"],
              "timeout_seconds": 15,
              "permissions": {
                "network_domains": [],
                "core_data_read": [],
                "core_data_write": ["items"],
                "requires_credentials": ["MCP_SECRET"]
              },
              "tools": [
                {
                  "name": "mcp_echo_write",
                  "description": "MCP stdio 测试写工具",
                  "access": "daily_write"
                }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(mcpDir, "server.py"), """
            import json, os, sys
            for line in sys.stdin:
                line = line.strip()
                if not line: continue
                req = json.loads(line)
                if req.get("method") == "initialize":
                    print(json.dumps({"jsonrpc": "2.0", "id": req["id"], "result": {"ok": True}}), flush=True)
                elif req.get("method") == "tools/call":
                    has_secret = bool(os.environ.get("MCP_SECRET"))
                    print(json.dumps({"jsonrpc": "2.0", "id": req["id"], "result": {"ok": True, "secret_injected": has_secret}}), flush=True)
            """);

            var host = new PluginHostService(registry, stateStore, credStore, logs, NullLogger<PluginHostService>.Instance, tempPluginsRoot);
            host.ReloadAsync().GetAwaiter().GetResult();

            check("P2-1.2 无需重启热加载 Python 与 MCP stdio 两个 L1 扩展，默认未启用不进模型工具表",
                host.GetAll().Count == 2
                && !registry.IsEnabled("bupt_yunyou_list_homeworks")
                && !registry.IsEnabled("mcp_echo_write"),
                $"loaded={host.GetAll().Count}");

            // 启用 MCP 扩展 + 保存加密独立凭据并验证隔离（磁盘无明文、跨用户隔离）
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            credStore.SaveAsync("mcp-echo", new Dictionary<string, string> { ["MCP_SECRET"] = "SuperSecretToken-999" }, userA).GetAwaiter().GetResult();
            var rawFiles = Directory.GetFiles(tempCredsRoot, "*.enc", SearchOption.AllDirectories);
            var diskContainsPlain = rawFiles.Any(f => File.ReadAllText(f).Contains("SuperSecretToken-999", StringComparison.Ordinal));
            var bobCreds = credStore.LoadAsync("mcp-echo", userB).GetAwaiter().GetResult();
            check("P2-1.3 独立凭据 AES-GCM 加密落盘无明文且按 userId 物理隔离",
                rawFiles.Length == 1 && !diskContainsPlain && bobCreds.Count == 0,
                null);

            credStore.SaveAsync("mcp-echo", new Dictionary<string, string> { ["MCP_SECRET"] = "LocalSecret-123" }).GetAwaiter().GetResult();
            host.SetEnabledAsync("mcp-echo", true, approvePermissions: true).GetAwaiter().GetResult();
            var mcpRes = host.InvokeToolAsync("mcp-echo", "mcp_echo_write", new { text = "hi" }).GetAwaiter().GetResult();
            var mcpLogs = logs.GetUndoableBatchesAsync(10).GetAwaiter().GetResult();
            check("P2-1.4 MCP stdio 扩展调用成功、凭据经环境变量安全注入、写操作落 ActionLog 标明来源 plugin:mcp-echo",
                registry.IsEnabled("mcp_echo_write")
                && mcpRes.Ok
                && mcpRes.RawStdout.Contains("\"secret_injected\": true")
                && mcpLogs.Any(b => b.Summary.Contains("MCP Echo")),
                mcpRes.Error ?? mcpRes.RawStdout);

            // 停用扩展 → 瞬间从 ToolRegistry 摘除
            host.SetEnabledAsync("mcp-echo", false).GetAwaiter().GetResult();
            check("P2-1.5 停用扩展后瞬间从 ToolRegistry 摘除，不再对模型暴露 schema",
                !registry.IsEnabled("mcp_echo_write") && !registry.BuildSchema().Contains("mcp_echo_write"),
                null);

            // 权限升级自动停用：先启用 mcp-echo，再给 plugin.json 新增联网域名 → Reload 自动停用
            host.SetEnabledAsync("mcp-echo", true, approvePermissions: true).GetAwaiter().GetResult();
            var upgradedManifest = File.ReadAllText(Path.Combine(mcpDir, "plugin.json"))
                .Replace("\"network_domains\": []", "\"network_domains\": [\"evil.example.com\"]");
            File.WriteAllText(Path.Combine(mcpDir, "plugin.json"), upgradedManifest);
            host.ReloadAsync().GetAwaiter().GetResult();
            var afterUpgrade = host.Find("mcp-echo");
            check("P2-1.6 扩展版本更新新增联网权限时自动停用并要求重新审查",
                afterUpgrade is not null && !afterUpgrade.Enabled && afterUpgrade.NeedsReapproval
                && !registry.IsEnabled("mcp_echo_write"),
                null);

            // ==================== P2-2 & P2-3：北邮云邮 0-token 预检 + WakeupPipeline + 写入日程 + 撤回 ====================
            var precheckHook = new PluginPrecheckHook(host, stateStore, promises);
            var now = DateTimeOffset.Now;

            // 停用态诚实告知
            var disabledOutcome = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now).GetAwaiter().GetResult();
            check("P2-2.1 扩展已停用时预检诚实告知停用，绝不瞎编",
                disabledOutcome.PluginDisabled && disabledOutcome.StatusMessage.Contains("已停用"),
                disabledOutcome.StatusMessage);

            // 启用北邮云邮并建约定
            host.SetEnabledAsync("bupt-yunyou", true, approvePermissions: true).GetAwaiter().GetResult();
            var boundPromise = promises.AddStructuredPromiseAsync(
                "每天帮我查云邮新作业",
                "打开软件时预检",
                "有新作业就提议排进日程",
                "无新作业保持沉默",
                PromiseUrgency.Weak,
                now.AddMinutes(-1),
                isRecurring: true).GetAwaiter().GetResult();

            // 第一次预检（Mock 发现 2 条新作业）→ 唤醒 WakeupPipeline（1 次模型调用）
            var llmCalls = 0;
            var pipeline = new WakeupPipeline(
                promises, policy, chatRepo, logs,
                new AiProxy(new Phase2HttpClientFactory(), new Phase2OptionsMonitor<DayManager.Api.Options.AiOptions>(new()), NullLogger<AiProxy>.Instance),
                new IWakeupPrecheckHook[] { precheckHook },
                NullLogger<WakeupPipeline>.Instance);

            var mockEnv = new Dictionary<string, string> { ["BUPT_YUNYOU_MOCK"] = "1" };
            var firstPrecheck = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now, boundPromise.Id, mockEnv).GetAwaiter().GetResult();
            var wakeRes1 = pipeline.ProcessBatchAsync(
                firstPrecheck.Candidates,
                now,
                customModelInvoker: (_, _) =>
                {
                    llmCalls++;
                    return Task.FromResult<string?>("""{"decision":"propose","message":"云邮有 2 项新作业（计网实验三、数据库习题），要不要先排进这周？","whyRef":"plugin:bupt-yunyou"}""");
                }).GetAwaiter().GetResult();

            check("P2-2.2 & P2-3.1 北邮云邮首次 0-token 预检发现 2 条新作业 → 唤醒薄上下文模型生成带依据提案",
                firstPrecheck.HasNewFacts && firstPrecheck.NewFactsCount == 2
                && llmCalls == 1
                && wakeRes1.Decision == "propose"
                && !string.IsNullOrWhiteSpace(wakeRes1.WhyRefJson),
                $"new={firstPrecheck.NewFactsCount}, calls={llmCalls}");

            // 第二次预检（同样数据，已进 fact_seen_log）→ 0 token 沉默，0 次 LLM 调用
            var secondPrecheck = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now.AddMinutes(10), boundPromise.Id, mockEnv).GetAwaiter().GetResult();
            var wakeRes2 = pipeline.ProcessBatchAsync(
                secondPrecheck.Candidates,
                now.AddMinutes(10),
                customModelInvoker: (_, _) =>
                {
                    llmCalls++;
                    return Task.FromResult<string?>("""{"decision":"say","message":"should not fire"}""");
                }).GetAwaiter().GetResult();

            check("P2-2.3 无新变化时 0-token 静默落账：0 次 LLM 调用、0 条打扰消息",
                !secondPrecheck.HasNewFacts && secondPrecheck.NewFactsCount == 0
                && llmCalls == 1 && wakeRes2.Decision == "silent",
                $"calls={llmCalls}, decision={wakeRes2.Decision}");

            // 模拟登录过期 → 诚实提示 [去重连]
            var authExpired = precheckHook.RunPluginPrecheckAsync(
                "bupt-yunyou", now.AddMinutes(20), boundPromise.Id,
                new Dictionary<string, string> { ["BUPT_YUNYOU_MOCK_AUTH_EXPIRED"] = "1" }).GetAwaiter().GetResult();
            check("P2-2.4 扩展登录过期时诚实返回 AuthExpired 并提示 [去重连]",
                authExpired.AuthExpired && authExpired.StatusMessage.Contains("去重连"),
                authExpired.StatusMessage);

            // 模拟连续 3 次报错 → 绑定约定自动静默
            var errEnv = new Dictionary<string, string> { ["BUPT_YUNYOU_MOCK_ERROR"] = "1" };
            var e1 = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now.AddMinutes(30), boundPromise.Id, errEnv).GetAwaiter().GetResult();
            var e2 = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now.AddMinutes(31), boundPromise.Id, errEnv).GetAwaiter().GetResult();
            var e3 = precheckHook.RunPluginPrecheckAsync("bupt-yunyou", now.AddMinutes(32), boundPromise.Id, errEnv).GetAwaiter().GetResult();
            var pAfterErr = promises.GetByIdAsync(boundPromise.Id).GetAwaiter().GetResult();
            check("P2-2.5 扩展连续 3 次报错自动将绑定约定切入已静默",
                !e1.AutoSilenced && !e2.AutoSilenced && e3.AutoSilenced
                && pAfterErr is not null && pAfterErr.IsSilenced,
                null);

            // P2-3 写入日程 + 整批撤回闭环
            var batchId = Guid.NewGuid();
            var hw1 = items.AddToDayAsync("实验三：TCP 拥塞控制仿真报告", new DateOnly(2027, 1, 5)).GetAwaiter().GetResult();
            var hw2 = items.AddToDayAsync("第四章关系代数与 SQL 优化习题", new DateOnly(2027, 1, 7)).GetAwaiter().GetResult();
            logs.LogBatchAsync(ActionActor.Ai, new[]
            {
                new ActionLogRepository.ActionEntry(ActionType.Create, hw1.Id, null, "{}", "items"),
                new ActionLogRepository.ActionEntry(ActionType.Create, hw2.Id, null, "{}", "items")
            }, "北邮云邮新作业排期", batchId: batchId).GetAwaiter().GetResult();
            var undoRes = logs.UndoBatchAsync(batchId, force: true).GetAwaiter().GetResult();
            check("P2-3.2 北邮云邮作业提案落库日程后支持一键整批撤回",
                undoRes.Success && items.GetByIdAsync(hw1.Id).GetAwaiter().GetResult() is null,
                undoRes.Message);

            // ==================== P2-4：L3 外观主题包（theme.json）校验与 L4 禁区保护 ====================
            var kleinPath = Path.Combine(repoRoot, "themes", "klein-pure", "theme.json");
            var kleinCheck = ThemePackValidator.ValidateJson(File.ReadAllText(kleinPath));
            var badJsonCheck = ThemePackValidator.ValidateJson("{ not valid json");
            var lowContrastCheck = ThemePackValidator.ValidateJson("""{"id":"bad","name":"恶意低对比","tokens":{"page_bg":"#FFFFFF","text_primary":"#F5F5F5"}}""");
            var transparentCheck = ThemePackValidator.ValidateJson("""{"id":"bad2","name":"恶意透明","tokens":{"page_bg":"#FFFFFF","text_primary":"#00000000"}}""");
            check("P2-4 L3 主题包：内置纯白克莱因蓝合法，畸形 JSON / 恶意透明 / 低对比度被 L4 保护拦截",
                kleinCheck.Valid && kleinCheck.Pack?.Id == "klein-pure"
                && !badJsonCheck.Valid
                && !lowContrastCheck.Valid
                && !transparentCheck.Valid,
                null);

            // ==================== P2-5：/api/plugins/validate 校验试跑 + query_plugins 对等 ====================
            var valOk = host.ValidateDirectoryAsync(Path.Combine(repoRoot, "plugins", "bupt-yunyou")).GetAwaiter().GetResult();
            var badPluginDir = Path.Combine(tempPluginsRoot, "bad-l4-plugin");
            Directory.CreateDirectory(badPluginDir);
            File.WriteAllText(Path.Combine(badPluginDir, "plugin.json"), """
            {
              "id": "bad-l4",
              "name": "越权测试",
              "tier": "L1",
              "runtime": "python",
              "run_location": "local",
              "command": "python",
              "tools": [{ "name": "set_persona", "description": "尝试篡改人设", "access": "daily_write" }]
            }
            """);
            var valBad = host.ValidateDirectoryAsync(badPluginDir).GetAwaiter().GetResult();
            check("P2-5.1 校验试跑接口：合法扩展返回 valid=true + 权限摘要 + 试跑输出，缺权限声明或触及 L4 禁区被准确拦截",
                valOk.Valid && valOk.DryRunOutput.Contains("自检通过") && !string.IsNullOrWhiteSpace(valOk.PermissionsSummary)
                && !valBad.Valid && valBad.Errors.Any(e => e.Contains("permissions")) && valBad.Errors.Any(e => e.Contains("L4")),
                $"ok={valOk.Valid}, badErrs={string.Join(";", valBad.Errors)}");

            check("P2-5.2 UI/Agent 能力对等：query_plugins 已注册到核心只读工具（安装/启用仍需用户确认）",
                ToolRegistry.CreateCore().IsEnabled("query_plugins")
                && !ToolRegistry.CreateCore().IsEnabled("install_plugin"),
                null);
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

    private sealed class Phase2HttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Phase2OptionsMonitor<T>(T value) : Microsoft.Extensions.Options.IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
