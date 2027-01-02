using System.Text.Json;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Plugins;
using DayManager.Data.Modules.Proactive;

namespace DayManager.Api.Modules.Plugins;

/// <summary>单次 0-token 预检的结构化执行结果。</summary>
public sealed record PrecheckRunOutcome(
    bool HasNewFacts,
    int NewFactsCount,
    bool PluginDisabled,
    bool AuthExpired,
    bool AutoSilenced,
    IReadOnlyList<WakeupCandidate> Candidates,
    string StatusMessage);

/// <summary>
/// Phase 2 · P2-2：两段式 0-token 预检实战实现（IWakeupPrecheckHook）：
/// - 先以 0 token 直接执行扩展的只读预检工具；
/// - 比对 fact_seen_log：无新变化 → 0 token 静默落账（不调 LLM、不发通知）；
/// - 有真实新增 → 产出脱敏结构化 WakeupCandidate 交 WakeupPipeline 唤醒薄上下文模型；
/// - 扩展已停用 / 鉴权失效 / 连续 3 次报错 → 诚实告知、提示 [去重连] 或自动静默约定。
/// </summary>
public sealed class PluginPrecheckHook : IWakeupPrecheckHook
{
    public string HookId => "plugins.l1.precheck";

    private readonly PluginHostService _host;
    private readonly PluginStateStore _stateStore;
    private readonly PromiseRepository _promises;

    public PluginPrecheckHook(
        PluginHostService host,
        PluginStateStore stateStore,
        PromiseRepository promises)
    {
        _host = host;
        _stateStore = stateStore;
        _promises = promises;
    }

    public async Task<IReadOnlyList<WakeupCandidate>> CheckAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var isCloudServer = string.Equals(
            Environment.GetEnvironmentVariable("DAYMANAGER_RUN_MODE"),
            "cloud",
            StringComparison.OrdinalIgnoreCase);

        var allCandidates = new List<WakeupCandidate>();
        foreach (var lp in _host.GetAll())
        {
            if (!lp.Enabled || lp.Manifest.Precheck is null) continue;
            // Phase 3 · P3-3：cloud 扩展仅在云端运行，local 扩展仅在本机运行
            if (!DayManager.Core.Modules.Sync.SyncMergeRules.ShouldExecutePluginOnHost(lp.Manifest.RunLocation, isCloudServer))
            {
                continue;
            }

            var outcome = await RunPluginPrecheckAsync(lp.Manifest.Id, now, ct: ct);
            allCandidates.AddRange(outcome.Candidates);
        }

        return allCandidates;
    }

    /// <summary>对单个扩展执行 0-token 预检并产出候选（支持绑定 PromiseId 与测试注入 extraEnv）。</summary>
    public async Task<PrecheckRunOutcome> RunPluginPrecheckAsync(
        string pluginId,
        DateTimeOffset now,
        Guid? promiseId = null,
        IDictionary<string, string>? extraEnv = null,
        CancellationToken ct = default)
    {
        var lp = _host.Find(pluginId);
        if (lp is null)
        {
            return new PrecheckRunOutcome(false, 0, true, false, false, Array.Empty<WakeupCandidate>(),
                $"未找到扩展「{pluginId}」。");
        }

        if (!lp.Enabled)
        {
            var msg = $"扩展「{lp.Manifest.Name}」已停用，本次未执行预检。";
            var disabledCandidate = new WakeupCandidate(
                FactKey: $"plugin_disabled:{pluginId}:{now:yyyyMMdd}",
                Source: WakeupTriggerSource.PrecheckHook,
                Urgency: PromiseUrgency.Weak,
                Title: $"{lp.Manifest.Name}已停用",
                Detail: msg,
                CreatedAt: now,
                PromiseId: promiseId,
                WhySource: $"plugin_disabled:{pluginId}");
            return new PrecheckRunOutcome(false, 0, true, false, false, new[] { disabledCandidate }, msg);
        }

        var precheck = lp.Manifest.Precheck;
        if (precheck is null || string.IsNullOrWhiteSpace(precheck.ToolName))
        {
            return new PrecheckRunOutcome(false, 0, false, false, false, Array.Empty<WakeupCandidate>(),
                "该扩展未声明预检工具。");
        }

        var state = await _stateStore.GetStateAsync(pluginId, ct);
        var res = await _host.InvokeToolAsync(pluginId, precheck.ToolName, new { }, dryRun: false, extraEnv: extraEnv, ct: ct);

        if (res.AuthExpired)
        {
            var msg = $"扩展「{lp.Manifest.Name}」登录已过期，请点击 [去重连] 更新凭据。";
            var authCandidate = new WakeupCandidate(
                FactKey: $"plugin_auth:{pluginId}:{now:yyyyMMddHH}",
                Source: WakeupTriggerSource.PrecheckHook,
                Urgency: PromiseUrgency.Weak,
                Title: $"{lp.Manifest.Name}需要重连",
                Detail: msg,
                CreatedAt: now,
                PromiseId: promiseId,
                WhySource: $"plugin_auth_expired:{pluginId}");
            return new PrecheckRunOutcome(false, 0, false, true, false, new[] { authCandidate }, msg);
        }

        if (!res.Ok || res.Payload is null)
        {
            state.ConsecutiveErrors++;
            state.LastCheckedAt = now;
            await _stateStore.SaveStateAsync(pluginId, state, ct);

            var silenced = false;
            if (promiseId is { } pid)
            {
                silenced = await _promises.RecordErrorAsync(pid, ct);
            }
            else if (state.ConsecutiveErrors >= WakeupRules.AutoSilenceThreshold)
            {
                silenced = true;
            }

            var errMsg = silenced
                ? $"扩展「{lp.Manifest.Name}」连续 {WakeupRules.AutoSilenceThreshold} 次报错，相关约定已自动切入静默。"
                : $"扩展「{lp.Manifest.Name}」预检失败：{res.Error}";
            return new PrecheckRunOutcome(false, 0, false, false, silenced, Array.Empty<WakeupCandidate>(), errMsg);
        }

        // 预检成功：提取 items[] 并与 fact_seen_log 比对
        state.ConsecutiveErrors = 0;
        state.LastCheckedAt = now;

        var seen = await _stateStore.GetSeenFactsAsync(pluginId, ct);
        var newKeys = new List<string>();
        var newDescriptions = new List<string>();
        var keyField = string.IsNullOrWhiteSpace(precheck.FactKeyField) ? "id" : precheck.FactKeyField;

        if (res.Payload.Value.TryGetProperty("items", out var itemsElem) && itemsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsElem.EnumerateArray())
            {
                var rawId = item.TryGetProperty(keyField, out var idProp) ? idProp.ToString() : item.GetRawText();
                var factKey = $"plugin:{pluginId}:{rawId}";
                if (seen.Contains(factKey)) continue;

                newKeys.Add(factKey);
                var title = item.TryGetProperty("title", out var tProp) ? tProp.GetString() : rawId;
                var ddl = item.TryGetProperty("deadline", out var dProp) ? dProp.GetString() : null;
                var course = item.TryGetProperty("course", out var cProp) ? cProp.GetString() : null;
                var desc = string.IsNullOrWhiteSpace(course) ? title : $"[{course}] {title}";
                if (!string.IsNullOrWhiteSpace(ddl)) desc += $"（截止 {ddl}）";
                newDescriptions.Add(desc ?? rawId);
            }
        }

        state.LastNewCount = newKeys.Count;
        await _stateStore.SaveStateAsync(pluginId, state, ct);

        if (newKeys.Count == 0)
        {
            // 无新变化：0 token 静默落账，不调 LLM、不发通知
            return new PrecheckRunOutcome(false, 0, false, false, false, Array.Empty<WakeupCandidate>(),
                $"上次查过：0 条新。");
        }

        await _stateStore.AddSeenFactsAsync(pluginId, newKeys, ct);

        var detail = $"发现 {newKeys.Count} 条新内容：{string.Join("；", newDescriptions)}";
        var candidate = new WakeupCandidate(
            FactKey: $"plugin:{pluginId}:batch:{string.Join(",", newKeys)}",
            Source: WakeupTriggerSource.PrecheckHook,
            Urgency: PromiseUrgency.Weak,
            Title: $"{lp.Manifest.Name}有 {newKeys.Count} 条新动态",
            Detail: detail,
            CreatedAt: now,
            PromiseId: promiseId,
            WhySource: $"plugin:{pluginId}");

        return new PrecheckRunOutcome(true, newKeys.Count, false, false, false, new[] { candidate }, detail);
    }
}
