using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Core.Ai;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Core.Profile;
using DayManager.Data.Repositories;

namespace DayManager.Api.Services;

/// <summary>
/// AgentService 的一部分（调模型的单次调用、解析、以及几个判定工具）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class AgentService
{
    /// <summary>
    /// 剔除 reply 里混进来的"模型对自己说的话"。实际实现在 <see cref="ReplyCleaner"/>，
    /// 放在 Core 是为了让冒烟测试能直接验证它——这段逻辑改错了标点，
    /// 用户第一眼就看得见，不能只在真实对话里碰运气。
    /// </summary>
    private static string CleanReply(string reply) => ReplyCleaner.Clean(reply);

    /// <summary>
    /// 调一次模型，把「网络重试 + 空内容重试」都收在这里，返回 content 或失败原因。
    ///
    /// 【为什么单独抽出来】
    /// 加了「查完再答」之后，一轮对话最多会调 MaxQueryRounds+1 次模型。
    /// 两轮必须走同一套重试和空内容兜底，复制一遍迟早只改了一边。
    /// </summary>
    private async Task<(string? Content, string? Error)> CallOnceAsync(ChatRequest request, CancellationToken ct)
    {
        var upstream = await _proxy.ChatAsync(request, ct);

        // 网络闪断、上游 5xx/限流：隔半秒重发一次多半就好。
        if (!upstream.Success && IsTransientStatus(upstream.StatusCode))
        {
            await Task.Delay(500, ct);
            upstream = await _proxy.ChatAsync(request, ct);
        }

        if (!upstream.Success)
        {
            return (null, $"调用 AI 失败：{upstream.Body}");
        }

        var content = ExtractContent(upstream.Body);

        // 空内容：原样重试一次，再不行就摘掉 json 模式（理由见原注释，此处从略）。
        // 推理模型偶发返回 200 + 空字符串，重发通常就有内容了。
        for (var attempt = 2; attempt <= 3 && string.IsNullOrWhiteSpace(content); attempt++)
        {
            LogEmpty("空内容，重试", upstream, attempt);
            await Task.Delay(400, ct);

            if (attempt == 3)
            {
                request.JsonMode = false;
            }

            upstream = await _proxy.ChatAsync(request, ct);
            if (!upstream.Success)
            {
                break;
            }

            content = ExtractContent(upstream.Body);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            if (!upstream.Success)
            {
                return (null, $"调用 AI 失败：{upstream.Body}");
            }

            LogEmpty("三次都空，放弃", upstream, 4);
            return (null, "这一句 AI 没有接住。换个说法再说一次？");
        }

        return (content, null);
    }

    /// <summary>解析模型输出。JSON 里截一段、或干脆是纯文本，两条兜底都留着。</summary>
    private static AgentReply? ParseReply(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentReply>(content, JsonOpts);
        }
        catch (JsonException)
        {
            // 它可能前后带了别的话（"好的，结果是：{...}"），把中间那段 JSON 截出来再试。
            return TryExtractJson(content);
        }
    }

    private static bool IsQuery(AiAction action) =>
        string.Equals(action.Op?.Trim(), "query", StringComparison.OrdinalIgnoreCase);

    private static bool IsSearch(AiAction action) =>
        string.Equals(action.Op?.Trim(), "search", StringComparison.OrdinalIgnoreCase);

    private static bool IsWeather(AiAction action) =>
        string.Equals(action.Op?.Trim(), "weather", StringComparison.OrdinalIgnoreCase);

    private static bool IsUsage(AiAction action) =>
        string.Equals(action.Op?.Trim(), "usage", StringComparison.OrdinalIgnoreCase);

    private static bool IsPromise(AiAction action) =>
        string.Equals(action.Op?.Trim(), "promise", StringComparison.OrdinalIgnoreCase);

    private static bool IsCancelPromise(AiAction action) =>
        string.Equals(action.Op?.Trim(), "cancel_promise", StringComparison.OrdinalIgnoreCase);

    /// <summary>定规矩动作。</summary>
    private static bool IsAddRule(AiAction action) =>
        string.Equals(action.Op?.Trim(), "add_rule", StringComparison.OrdinalIgnoreCase);

    /// <summary>成就记录动作。</summary>
    private static bool IsRecordGrowth(AiAction action) =>
        string.Equals(action.Op?.Trim(), "record_growth", StringComparison.OrdinalIgnoreCase);

    private static bool IsFulfillPromise(AiAction action) =>
        string.Equals(action.Op?.Trim(), "fulfill_promise", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析"这件事发生在哪天"（成就）。空 = 今天。
    ///
    /// 【为什么允许空】报喜时大多数人不报日期（"论文投出去了"就是刚才）。
    /// 但"上个月拿的奖"必须能记，所以给一个可空日期，AI 说得出就带上。
    /// </summary>
    private static DateTimeOffset? ParseAchievedAt(string? date)
    {
        if (!DateOnly.TryParseExact(date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return null;
        }

        var local = d.ToDateTime(new TimeOnly(12, 0));
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>
    /// 解析委托的到期时刻。日期必填，时间可空。
    ///
    /// 【为什么只有日期时默认上午 9 点】
    /// 「明天问问我报告」这种话，早上问是自然的，凌晨 0 点问是骚扰。
    /// 委托是"到点说一句"的东西，没有一个能晚多久的余地——
    /// 它不像提醒可以补发，过了那天就该作废（见 ProactiveKind.FollowUp）。
    /// </summary>
    private static DateTimeOffset? ParseDelegationDue(string? date, string? time, int dayStartHour = 0)
    {
        if (!DateOnly.TryParseExact(date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return null;
        }

        // 【没给时刻时落在「那天日界」】旧版写死 9:00，于是「明天提醒我」会变成
        // 「明天 9 点提醒我」——一个用户从没说过的时间，还会显示在委托列表里。
        // 委托只说「哪天」时，语义就是"那天第一次见着他时说"，
        // 那正好等于日界（DayClock 的起点）。给了 time 的照它走。
        var at = new TimeOnly(Math.Clamp(dayStartHour, 0, 23), 0);

        if (!string.IsNullOrWhiteSpace(time)
            && TimeOnly.TryParseExact(time.Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            at = parsed;
        }

        var local = d.ToDateTime(at);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>
    /// 执行一批只读查询，把结果拼成一段给模型看的字。只读：不写库、不进撤销批次。
    ///
    /// 【为什么用 GetDayListAsync 而不是 GetDayReviewAsync】
    /// query 是「把界面翻到那天会看到的样子」还给它——用户能看到什么，它就能看到什么。
    /// 回顾段用 ReviewAsync 是怕逐日拼 7 天时旧账重复 7 遍；这里一次只查用户点名的
    /// 那几天，重复恰恰是界面的真实样子，不该替它抹掉，只要把「这是同一条」说破。
    /// </summary>
    private async Task<string> RunQueriesAsync(IReadOnlyList<AiAction> queries, CancellationToken ct)
    {
        var days = new SortedSet<DateOnly>();
        var notes = new List<string>();

        foreach (var q in queries)
        {
            var spec = DayQuery.Parse(q.Date, q.DateTo);
            if (!spec.Valid)
            {
                notes.Add($"- 有一条查询没接住：{spec.Error}。");
                continue;
            }

            if (spec.Clipped)
            {
                notes.Add($"- 查询范围超过 {DayQuery.MaxSpanDays} 天，已截到前 {DayQuery.MaxSpanDays} 天。");
            }

            foreach (var d in spec.Enumerate())
            {
                days.Add(d);
            }
        }

        if (days.Count == 0)
        {
            return notes.Count > 0
                ? string.Join("\n", notes) + "\n（这次没查到任何一天，别编。）"
                : "（这次没查到任何一天，别编。）";
        }

        var lines = new List<string>();
        foreach (var d in days)
        {
            var list = await _items.GetDayListAsync(d, await _policy.GetDayStartHourAsync(ct), ct);
            var head = $"{d:MM-dd}（{d:dddd}）";

            if (list.Count == 0)
            {
                lines.Add($"{head}：空");
                continue;
            }

            lines.Add(head + "\n" + string.Join('\n', list.Select(i =>
                $"  - id={i.Id} | {i.Title} | {StatusName(i.Status)}" +
                (i.StartAt is { } st ? $" | {st.ToLocalTime():HH:mm}" : "") +
                (i.ActualMinutes is > 0 ? $" | 实际 {i.ActualMinutes} 分钟" : "") +
                (i.EstimateMinutes is > 0 ? $" | 预计 {i.EstimateMinutes} 分钟" : ""))));
        }

        // 界面翻页口径会把未完成的旧账并进每一个过去的日子。不说破，
        // 模型会把同一条记录当成好几件不同的事。
        lines.Add("说明：上面是界面翻到那天会看到的样子。未完成的老账会在多个日子里重复出现，那是同一条记录，不是多件事；写着「空」是真的没安排，不是没查到。");
        // 常驻项不属于任何一天，按天查询天然查不到。不说破，模型容易把
        // 「查了几天都没这条」当成「这人没这件事」，甚至回一句「没查到」。
        lines.Add("另外，「一直悬着、还没到截止日的事」不属于任何一天，按天查询不会带出来；它们已经整段列在系统提示里，别因为这里没看到就说没有。");

        if (notes.Count > 0)
        {
            lines.InsertRange(0, notes);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// 执行一批联网搜索，把结果拼成一段给模型看的字。只读：不写库、不进撤销批次。
    /// 搜索失败（没配 key、超时、上游报错）由 WebSearchService 自己消化成一句说明，
    /// 这里不做额外处理——搜索是加分项，不能因为它坏了整轮对话。
    /// </summary>
    private async Task<string> RunSearchesAsync(
        IReadOnlyList<AiAction> searches, string? chatKey, string? searchKey, CancellationToken ct)
    {
        var lines = new List<string>();

        foreach (var s in searches)
        {
            if (string.IsNullOrWhiteSpace(s.Query))
            {
                lines.Add("- 有一条搜索没接住：没给 query。");
                continue;
            }

            lines.Add($"【搜了：{s.Query}】\n{await _search.SearchAsync(s.Query, chatKey, searchKey, ct)}");
        }

        return string.Join("\n\n", lines);
    }

    /// <summary>
    /// 执行一批天气查询，把结果拼成给模型看的字。只读：不写库、不进撤销批次。
    /// 天气走 Open-Meteo（结构化数据），不是网页搜索——网页搜索对「北京天气」
    /// 经常返回报纸首页链接、没有温度，所以单独接一个稳定的数据源。
    /// </summary>
    private async Task<string> RunWeathersAsync(IReadOnlyList<AiAction> weathers, CancellationToken ct)
    {
        var lines = new List<string>();

        foreach (var w in weathers)
        {
            if (string.IsNullOrWhiteSpace(w.Query))
            {
                lines.Add("- 有一条天气查询没接住：没给地点。");
                continue;
            }

            lines.Add($"【查了天气：{w.Query}】\n{await _weather.GetAsync(w.Query, ct)}");
        }

        return string.Join("\n\n", lines);
    }

    /// <summary>
    /// 执行一批「查使用时长」，把结果拼成给模型看的字。只读：不写库、不进撤销批次。
    /// 数据每 5 秒采一次前台应用、一直都有，但平时不塞进上下文——
    /// 他问「今天刷了多久 / 哪个应用待最久 / 娱乐多久」时才查出来答，平时不盯着。
    /// </summary>
    private async Task<string> RunUsagesAsync(IReadOnlyList<AiAction> usages, CancellationToken ct)
    {
        var lines = new List<string>();

        foreach (var u in usages)
        {
            // 屏幕时长按日历日（时间账口径），不是任务归属；这条和日界无关。
            var day = ParseDay(u.Date) ?? DateOnly.FromDateTime(DateTime.Now);

            var summary = await _usage.GetDaySummaryAsync(day, ct);
            var apps = await _usage.GetAppTotalsAsync(day, ct);

            var parts = new List<string>
            {
                $"【{day:yyyy-MM-dd}（{day:dddd}）的使用】",
                $"坐在屏幕前 {summary.TotalSeconds / 60} 分钟，其中娱乐 {summary.EntertainmentSeconds / 60} 分钟；",
                $"另有没开电脑、在任务上计了时的 {summary.WorkSeconds / 60} 分钟，合计有记录 {summary.AccountedSeconds / 60} 分钟（重叠只算一次）。"
            };

            if (apps.Count > 0)
            {
                var top = apps.OrderByDescending(a => a.Seconds)
                    .Take(8)
                    .Select(a => $"{a.DisplayName} {a.Seconds / 60} 分钟" + (a.IsEntertainment ? "（娱乐）" : ""));
                parts.Add("各应用（按用时排）：" + string.Join("、", top));
            }

            parts.Add("（这几个数只覆盖屏幕前 + 计了时的；吃饭、睡觉、出门、纸上做题不在这里面，别拿娱乐时长说他「今天都在玩」。）");

            lines.Add(string.Join("\n", parts));
        }

        return string.Join("\n\n", lines);
    }

    private static DateOnly? ParseDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    /// <summary>
    /// 系统提示词。
    ///
    /// 【为什么要在这里写清楚"跳过"和"放弃"的区别】
    /// 模型不知道这两个状态在我们的系统里后果相反（一个明天回来，一个永不再现）。
    /// 不写清楚，它遇到"今天不做"就会随便挑一个，
    /// 用户以为只是今天不做，结果那条任务再也不出现了——
    /// 这是最伤人的一类错误，因为它表现为"软件帮我弄丢了事情"。
    /// </summary>

    private static string StatusName(ItemStatus status) => status.ToDisplayName();

    /// <summary>给撤销列表用的一句话摘要，例如"改了 3 条"。</summary>
    private static string Summarize(IReadOnlyList<AiAction> actions)
    {
        var ops = actions.Select(x => x.Op?.ToLowerInvariant()).ToList();

        var verb = ops.Contains("create") ? "新建"
            : ops.Contains("delete") ? "删除"
            : ops.Contains("reschedule") ? "改期"
            : ops.Contains("set_status") ? "改状态"
            : "调整";

        return $"{verb} {actions.Count} 条";
    }

    /// <summary>
    /// 从一段可能夹着别的文字的回复里截出 JSON 再试一次。
    ///
    /// 【为什么要这一步】
    /// 模型偶尔会在 JSON 前后加一句"好的，结果是："，
    /// 整段直接解析必然失败，而里面的 JSON 其实是好的。
    /// 丢掉前后那些话就能救回来，比当成失败有用得多。
    /// </summary>
    private static AgentReply? TryExtractJson(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');

        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AgentReply>(content[start..(end + 1)], JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 从 OpenAI 格式的响应里取出模型说的话。
    ///
    /// 【为什么不用强类型反序列化整个响应】
    /// 不同供应商返回的字段细节有出入（有的多一个 reasoning_content，有的字段为 null）。
    /// 强类型绑定会因为一个没预料到的字段就整体失败，
    /// 而这里真正需要的只有 choices[0].message.content 这一个值。
    /// </summary>
    private static string? ExtractContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var message = choices[0].GetProperty("message");
            if (!message.TryGetProperty("content", out var content))
            {
                return null;
            }

            // 【为什么不再退回 reasoning_content】
            // 这是推理模型（deepseek-flash 会返回 reasoning_content）。
            // 原写法是 content 为空就拿 reasoning 顶上，理由是"总比说 AI 没说话强"——
            // 但这个理由站不住：reasoning 是模型对自己说的话
            // （"用户在问什么""我应该怎么回答"），把它显示给用户，
            // 正是用户反馈的那个问题：AI 在自言自语。
            // 空就让它空，上层会给一句能接住的话，比给人看内心独白强。
            return content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 429 和 5xx 值得重试；400/401/403 这类重发了也一样，不值得。
    /// 503 也不重试：它在本代理里还承担"没配密钥"的含义，重试只是白等半秒。
    /// </summary>
    private static bool IsTransientStatus(int statusCode) => AiProxy.IsTransient(statusCode);

    /// <summary>
    /// 记一条"空内容"。控制台和文件各一份：控制台给开发时看，
    /// 文件给"后端由客户端拉起、控制台没人看得见"的时候看。
    /// </summary>
    private void LogEmpty(string what, AiProxyResult upstream, int attempt)
    {
        var detail = $"finish_reason={ExtractFinishReason(upstream.Body)}"
                     + $"，usage={ExtractUsage(upstream.Body)}"
                     + $"，requestId={ExtractRequestId(upstream.Body)}";

        _logger.LogWarning("{What}（第 {Attempt} 次尝试）。{Detail}", what, attempt, detail);
        AiDiagnostics.Log($"[agent] {what}（第 {attempt} 次尝试）  {detail}");
    }

    /// <summary>
    /// 取 finish_reason。空内容时它是唯一的线索：
    /// "length" 表示额度被推理吃光了，"stop" 则是模型主动结束了却什么都没说。
    /// </summary>
    private static string ExtractFinishReason(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("finish_reason", out var reason))
            {
                return reason.ValueKind == JsonValueKind.String ? reason.GetString() ?? "?" : "?";
            }
        }
        catch (JsonException)
        {
            // 解析不了就算了：这只是日志里的补充信息，不该因为它让整轮失败。
        }

        return "?";
    }

    /// <summary>
    /// 取 token 用量。重点看 completion_tokens 是不是已经顶到 max_tokens——
    /// 顶到了就说明推理把额度吃完了，该调 max_tokens 而不是重试。
    /// </summary>
    private static string ExtractUsage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("usage", out var usage))
            {
                var completion = usage.TryGetProperty("completion_tokens", out var c) ? c.ToString() : "?";
                var prompt = usage.TryGetProperty("prompt_tokens", out var p) ? p.ToString() : "?";
                var reasoning = usage.TryGetProperty("reasoning_tokens", out var r) ? r.ToString() : "-";
                return $"completion={completion} prompt={prompt} reasoning={reasoning}";
            }
        }
        catch (JsonException)
        {
            // 同上，日志信息缺失不致命。
        }

        return "?";
    }

    /// <summary>
    /// 取上游请求 id。真要去问供应商"这次调用为什么是空的"，只有这个号能查。
    /// </summary>
    private static string ExtractRequestId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("id", out var id))
            {
                return id.ValueKind == JsonValueKind.String ? id.GetString() ?? "?" : "?";
            }
        }
        catch (JsonException)
        {
            // 同上。
        }

        return "?";
    }


}
