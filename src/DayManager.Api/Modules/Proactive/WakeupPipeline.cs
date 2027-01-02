using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Modules.Chat;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Common;
using DayManager.Data.Modules.Chat;
using DayManager.Data.Modules.Proactive;
using DayManager.Data.Modules.Settings;
using ChatMessage = DayManager.Api.Models.ChatMessage;
using CoreChatMessage = DayManager.Core.Entities.ChatMessage;

namespace DayManager.Api.Modules.Proactive;

/// <summary>WakeupPipeline 薄上下文 JSON 决策结果。</summary>
public sealed class WakeupDecisionPayload
{
    public string Decision { get; set; } = "silent"; // say / propose / silent
    public string Message { get; set; } = string.Empty;
    public string? WhyRef { get; set; }
    public string? FocusCard { get; set; }
    public string? FactKey { get; set; }
}

/// <summary>一次流水线执行的结果。</summary>
public sealed record WakeupRunResult(
    string Decision,
    string Message,
    string? WhyRefJson,
    bool UsedFallbackTemplate,
    bool QueuedForDnd,
    bool CircuitTripped,
    string? FocusCard = null);

/// <summary>
/// 统一主动触发流水线（Phase 1 · WP2）：
/// ① 4 类确定性触发源（平时 0 token）→ ② 2–5s 合并缓冲 → ③ 统一闸门（总暂停/勿扰/每日 30 次熔断/去重/防插队）
/// → ④ 薄上下文 JSON 决策（强时效 >30s 或断网直接走本地模板兜底）→ ⑤ 投递、写对话、留痕与自动静默。
/// </summary>
public sealed class WakeupPipeline
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly PromiseRepository _promises;
    private readonly PolicyRepository _policy;
    private readonly ChatRepository _chat;
    private readonly ActionLogRepository _logs;
    private readonly AiProxy _proxy;
    private readonly IEnumerable<IWakeupPrecheckHook> _precheckHooks;
    private readonly ILogger<WakeupPipeline> _logger;

    /// <summary>进程内已处理过的 fact_key 去重集合（线程安全，定期清理过期项）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _seenFactKeys = new(StringComparer.OrdinalIgnoreCase);

    public WakeupPipeline(
        PromiseRepository promises,
        PolicyRepository policy,
        ChatRepository chat,
        ActionLogRepository logs,
        AiProxy proxy,
        IEnumerable<IWakeupPrecheckHook> precheckHooks,
        ILogger<WakeupPipeline> logger)
    {
        _promises = promises;
        _policy = policy;
        _chat = chat;
        _logs = logs;
        _proxy = proxy;
        _precheckHooks = precheckHooks;
        _logger = logger;
    }

    /// <summary>
    /// Phase 2 · P2-2：先以 0 token 运行全部已注册的 IWakeupPrecheckHook，
    /// 无变化直接静默返回（0 次模型调用），有新增变化才喂给 ProcessBatchAsync 唤醒薄上下文模型。
    /// </summary>
    public async Task<WakeupRunResult> RunPrecheckHooksAsync(
        DateTimeOffset now,
        AiOverride? ai = null,
        Func<string, CancellationToken, Task<string?>>? customModelInvoker = null,
        CancellationToken ct = default)
    {
        var collected = new List<WakeupCandidate>();
        foreach (var hook in _precheckHooks)
        {
            try
            {
                var found = await hook.CheckAsync(now, ct);
                if (found.Count > 0)
                {
                    collected.AddRange(found);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "IWakeupPrecheckHook 执行异常：{HookId}", hook.HookId);
            }
        }

        if (collected.Count == 0)
        {
            return new WakeupRunResult("silent", string.Empty, null, false, false, false);
        }

        return await ProcessBatchAsync(collected, now, ai: ai, customModelInvoker: customModelInvoker, ct: ct);
    }

    /// <summary>
    /// 处理一批候选（或定时巡检触发）：
    /// 支持注入 customModelInvoker 用于测试模拟超时 >30s / 断网兜底。
    /// </summary>
    public async Task<WakeupRunResult> ProcessBatchAsync(
        IReadOnlyList<WakeupCandidate> rawCandidates,
        DateTimeOffset now,
        DateTimeOffset? lastUserMessageAt = null,
        bool isUserTyping = false,
        AiOverride? ai = null,
        Func<string, CancellationToken, Task<string?>>? customModelInvoker = null,
        TimeSpan? strongTimeoutOverride = null,
        CancellationToken ct = default)
    {
        // ② 合并缓冲（2–5 秒窗口，fact_key 去重）
        var batch = WakeupRules.Coalesce(rawCandidates);
        if (batch.Count == 0)
        {
            return new WakeupRunResult("silent", string.Empty, null, false, false, false);
        }

        // 读取闸门状态
        var allPaused = await _policy.GetBoolAsync(PolicyKeys.PromisesPausedAll, false, ct);
        var dndRaw = await _policy.GetRawAsync(PolicyKeys.DndUntil, ct);
        DateTimeOffset? dndUntil = DateTimeOffset.TryParse(dndRaw, out var parsedDnd) ? parsedDnd : null;

        var todayKey = PolicyKeys.WakeupDailyCountPrefix + now.LocalDateTime.ToString("yyyy-MM-dd");
        var dailyCount = await _policy.GetIntAsync(todayKey, 0, ct);
        var dailyLimit = await _policy.GetIntAsync(PolicyKeys.WakeupDailyLimit, WakeupRules.DefaultDailyAutoCallLimit, ct);

        var seenSnapshot = new HashSet<string>(_seenFactKeys.Keys, StringComparer.OrdinalIgnoreCase);
        var gateCtx = new WakeupGateContext(
            now, allPaused, dndUntil, dailyCount, dailyLimit,
            lastUserMessageAt, isUserTyping, seenSnapshot);

        // 先检查是否已有勿扰期间攒下的队列且勿扰刚刚结束 → 立刻合并补发 1 条
        if (dndUntil is null || now >= dndUntil.Value)
        {
            var catchup = await FlushDndQueueIfAnyAsync(now, ct);
            if (catchup is not null && batch.All(c => c.Urgency == PromiseUrgency.Weak))
            {
                return catchup;
            }
        }

        var allowed = new List<WakeupCandidate>();
        var fallbackOnly = new List<WakeupCandidate>();
        var dndDeferred = new List<WakeupCandidate>();
        var circuitTripped = false;

        foreach (var c in batch)
        {
            var decision = WakeupRules.EvaluateGate(c, gateCtx);
            switch (decision)
            {
                case WakeupGateDecision.Allow:
                    allowed.Add(c);
                    break;
                case WakeupGateDecision.AllowFallbackOnly:
                    fallbackOnly.Add(c);
                    circuitTripped = true;
                    break;
                case WakeupGateDecision.DeferredByDnd:
                    dndDeferred.Add(c);
                    break;
                case WakeupGateDecision.TrippedDailyLimit:
                    circuitTripped = true;
                    break;
            }
        }

        // 勿扰期间的弱时效候选入队暂存
        if (dndDeferred.Count > 0)
        {
            await EnqueueDndAsync(dndDeferred, ct);
            if (allowed.Count == 0 && fallbackOnly.Count == 0)
            {
                return new WakeupRunResult("silent", string.Empty, null, false, QueuedForDnd: true, CircuitTripped: circuitTripped);
            }
        }

        // 仅熔断超限且没有强时效：跳闸返回轻提示
        if (allowed.Count == 0 && fallbackOnly.Count == 0)
        {
            if (circuitTripped)
            {
                var tripMsg = $"今日后台主动调用已达上限（{dailyLimit} 次），已自动熔断暂停弱时效主动消息（手动聊天与强提醒不受影响）。建议排查是否有异常约定。";
                return new WakeupRunResult("silent", tripMsg, null, false, false, CircuitTripped: true);
            }

            return new WakeupRunResult("silent", string.Empty, null, false, false, false);
        }

        // 若只有强时效且熔断已触发 → 直接走本地模板兜底
        if (allowed.Count == 0 && fallbackOnly.Count > 0)
        {
            return await DeliverFallbackAsync(fallbackOnly[0], now, circuitTripped: true, ct);
        }

        // ④ 薄上下文 JSON 决策（带强时效 30 秒超时兜底）
        var primary = allowed.FirstOrDefault(c => c.Urgency == PromiseUrgency.Strong) ?? allowed[0];
        var isStrong = primary.Urgency == PromiseUrgency.Strong;

        // 记录后台主动调模型次数（不含手动聊天）
        await _policy.SetAsync(todayKey, (dailyCount + 1).ToString(), PolicySource.System, "WakeupPipeline 后台主动计数", ct);

        var prompt = BuildThinDecisionPrompt(allowed);
        var timeout = strongTimeoutOverride ?? TimeSpan.FromSeconds(WakeupRules.StrongFallbackTimeoutSeconds);

        string? rawModelOutput = null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (isStrong)
            {
                timeoutCts.CancelAfter(timeout);
            }

            if (customModelInvoker is not null)
            {
                rawModelOutput = await customModelInvoker(prompt, timeoutCts.Token);
            }
            else
            {
                var req = new ChatRequest
                {
                    Messages = new List<ChatMessage> { new() { Role = "system", Content = prompt } },
                    JsonMode = true,
                    MaxTokens = 400,
                    Ai = ai
                };
                var resp = await _proxy.ChatAsync(req, timeoutCts.Token);
                if (resp.Success)
                {
                    rawModelOutput = AiProxy.ExtractContent(resp.Body);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && isStrong)
        {
            _logger.LogWarning("WakeupPipeline 强时效提醒超时（>{Sec}s），切本地模板兜底：{Title}",
                timeout.TotalSeconds, primary.Title);
            return await DeliverFallbackAsync(primary, now, circuitTripped, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WakeupPipeline 调模型异常：{Title}", primary.Title);
            if (primary.PromiseId is { } pid)
            {
                await HandlePromiseErrorAsync(pid, ct);
            }

            if (isStrong)
            {
                return await DeliverFallbackAsync(primary, now, circuitTripped, ct);
            }

            return new WakeupRunResult("silent", string.Empty, null, false, false, circuitTripped);
        }

        if (string.IsNullOrWhiteSpace(rawModelOutput))
        {
            if (isStrong)
            {
                return await DeliverFallbackAsync(primary, now, circuitTripped, ct);
            }

            return new WakeupRunResult("silent", string.Empty, null, false, false, circuitTripped);
        }

        var payload = ParseDecision(rawModelOutput);
        if (payload is null || string.Equals(payload.Decision, "silent", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(payload.Message))
        {
            if (isStrong)
            {
                return await DeliverFallbackAsync(primary, now, circuitTripped, ct);
            }

            return new WakeupRunResult("silent", string.Empty, null, false, false, circuitTripped);
        }

        // ⑤ 投递：写对话 + 记 fact_key + 留痕
        var whyJson = JsonSerializer.Serialize(new
        {
            source = primary.Source.ToString(),
            promiseId = primary.PromiseId,
            title = primary.Title,
            why = payload.WhyRef ?? primary.WhySource ?? primary.Detail
        }, JsonOpts);

        await DeliverMessageAsync(allowed, payload.Message.Trim(), whyJson, now, ct);

        return new WakeupRunResult(
            payload.Decision,
            payload.Message.Trim(),
            whyJson,
            UsedFallbackTemplate: false,
            QueuedForDnd: false,
            CircuitTripped: circuitTripped,
            FocusCard: payload.FocusCard);
    }

    /// <summary>检查并刷新勿扰期间攒下的队列：勿扰到期瞬间合并补发 1 条。</summary>
    public async Task<WakeupRunResult?> FlushDndQueueIfAnyAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var dndRaw = await _policy.GetRawAsync(PolicyKeys.DndUntil, ct);
        if (DateTimeOffset.TryParse(dndRaw, out var dndUntil) && now < dndUntil)
        {
            return null;
        }

        var queueRaw = await _policy.GetRawAsync(PolicyKeys.WakeupDndQueue, ct);
        if (string.IsNullOrWhiteSpace(queueRaw))
        {
            return null;
        }

        List<WakeupCandidate>? queued;
        try
        {
            queued = JsonSerializer.Deserialize<List<WakeupCandidate>>(queueRaw, JsonOpts);
        }
        catch (JsonException)
        {
            queued = null;
        }

        await _policy.SetAsync(PolicyKeys.WakeupDndQueue, string.Empty, PolicySource.System, "清空已补发的勿扰队列", ct);

        if (queued is null || queued.Count == 0)
        {
            return null;
        }

        var merged = WakeupRules.Coalesce(queued, TimeSpan.FromHours(24));
        var text = WakeupRules.RenderDndCatchupSummary(merged);
        var whyJson = JsonSerializer.Serialize(new
        {
            source = "DndCatchup",
            count = merged.Count,
            items = merged.Select(m => m.Title).ToList()
        }, JsonOpts);

        await DeliverMessageAsync(merged, text, whyJson, now, ct);
        return new WakeupRunResult("say", text, whyJson, UsedFallbackTemplate: true, QueuedForDnd: false, CircuitTripped: false);
    }

    /// <summary>扫描所有注册的 Phase 2 预检钩子（本期空挂接口）。</summary>
    public async Task<List<WakeupCandidate>> RunPrecheckHooksAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var result = new List<WakeupCandidate>();
        foreach (var hook in _precheckHooks)
        {
            try
            {
                var items = await hook.CheckAsync(now, ct);
                result.AddRange(items);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WakeupPrecheckHook {HookId} 执行失败", hook.HookId);
            }
        }

        return result;
    }

    private async Task<WakeupRunResult> DeliverFallbackAsync(
        WakeupCandidate candidate, DateTimeOffset now, bool circuitTripped, CancellationToken ct)
    {
        var text = WakeupRules.RenderStrongFallback(candidate);
        var whyJson = JsonSerializer.Serialize(new
        {
            source = candidate.Source.ToString(),
            promiseId = candidate.PromiseId,
            title = candidate.Title,
            why = candidate.WhySource ?? "强时效本地模板兜底"
        }, JsonOpts);

        await DeliverMessageAsync(new[] { candidate }, text, whyJson, now, ct);
        return new WakeupRunResult("say", text, whyJson, UsedFallbackTemplate: true, QueuedForDnd: false, CircuitTripped: circuitTripped);
    }

    private async Task DeliverMessageAsync(
        IReadOnlyList<WakeupCandidate> candidates,
        string text,
        string whyJson,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c.FactKey))
            {
                _seenFactKeys[c.FactKey] = now;
            }

            if (c.PromiseId is { } pid)
            {
                await _promises.MarkTriggeredAsync(pid, now, ct);
            }
        }

        if (_seenFactKeys.Count > 2000)
        {
            var cutoff = now.AddHours(-48);
            foreach (var kv in _seenFactKeys)
            {
                if (kv.Value < cutoff)
                {
                    _seenFactKeys.TryRemove(kv.Key, out _);
                }
            }
        }

        var msg = await _chat.AddAsync(CoreChatMessage.RoleAssistant, text, ct: ct, whyRefJson: whyJson);

        await _logs.LogBatchAsync(
            ActionActor.Ai,
            new[] { new ActionLogRepository.ActionEntry(ActionType.Create, msg.Id, null, whyJson, "wakeup") },
            $"主动触达：{(text.Length > 40 ? text[..40] + "…" : text)}",
            ct);
    }

    private async Task EnqueueDndAsync(IReadOnlyList<WakeupCandidate> incoming, CancellationToken ct)
    {
        var existingRaw = await _policy.GetRawAsync(PolicyKeys.WakeupDndQueue, ct);
        var list = new List<WakeupCandidate>();
        if (!string.IsNullOrWhiteSpace(existingRaw))
        {
            try
            {
                list = JsonSerializer.Deserialize<List<WakeupCandidate>>(existingRaw, JsonOpts) ?? new List<WakeupCandidate>();
            }
            catch (JsonException) { }
        }

        var seen = new HashSet<string>(list.Select(x => x.FactKey), StringComparer.OrdinalIgnoreCase);
        foreach (var c in incoming)
        {
            if (seen.Add(c.FactKey))
            {
                list.Add(c);
            }
        }

        await _policy.SetAsync(PolicyKeys.WakeupDndQueue, JsonSerializer.Serialize(list, JsonOpts), PolicySource.System, "勿扰期间暂存弱时效消息", ct);
    }

    private async Task HandlePromiseErrorAsync(Guid promiseId, CancellationToken ct)
    {
        var silenced = await _promises.RecordErrorAsync(promiseId, ct);
        if (silenced)
        {
            var p = await _promises.GetByIdAsync(promiseId, ct);
            var title = p?.Content ?? "某条约定";
            await _chat.AddAsync(
                CoreChatMessage.RoleAssistant,
                $"「{title}」连续 3 次执行出错，我先帮你切到已静默了，需要时在约定列表里随时打开。",
                ct: ct);
        }
    }

    private static string BuildThinDecisionPrompt(IReadOnlyList<WakeupCandidate> batch)
    {
        var lines = batch.Select(c => $"- [{c.Source}/{c.Urgency}] {c.Title}：{c.Detail} (fact_key={c.FactKey})");
        return string.Join('\n', new[]
        {
            "你是用户的生活搭子，现在由确定性触发源叫醒，请决定是否开口说话。",
            "待处理触发事件：",
            string.Join('\n', lines),
            "严格输出 JSON：{\"decision\":\"say|propose|silent\",\"message\":\"一句话自然提醒\",\"whyRef\":\"来源依据\",\"focusCard\":null,\"factKey\":\"...\"}"
        });
    }

    private static WakeupDecisionPayload? ParseDecision(string raw)
    {
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WakeupDecisionPayload>(raw[start..(end + 1)], JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
