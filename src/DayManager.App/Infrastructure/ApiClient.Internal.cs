using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DayManager.App.Modules.Memory;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Infrastructure;

/// <summary>
/// ApiClient 的一部分（内部：解析 / 拼 URL / 错误翻译 / 记忆接口）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ApiClient
{
    // ================= 内部 =================

    /// <summary>
    /// 读后端响应用的反序列化选项：大小写不敏感。
    ///
    /// 【为什么这一行值得单独强调】
    /// 后端是 C#，序列化出来是 camelCase（batchId）；客户端字段名是 PascalCase（BatchId）。
    /// System.Text.Json 默认**大小写敏感**，配错的后果不是报错，
    /// 而是所有字段静默变成默认值——表现为"撤销成功了但什么都没发生"。
    /// 这个项目已经因为同一类问题踩过一次（token 读成空导致 401）。
    /// </summary>
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static AgentTurn ParseAgentTurn(string body)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<AgentTurn>(body, ReadOpts);
            return dto ?? AgentTurn.Fail("AI 服务返回的内容是空的。");
        }
        catch (JsonException ex)
        {
            return AgentTurn.Fail($"解析 AI 服务返回内容失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 每次请求都现拼完整 URL，而不是把基址写进 HttpClient.BaseAddress。
    ///
    /// 【为什么】BaseAddress 是 HttpClient 实例级的，改起来要重建客户端；
    /// 而服务器地址是可以在运行时改的（换成 Tailscale 地址、换成云服务器地址）。
    /// 现拼虽然多几次字符串连接，但省掉了"改地址要重建客户端"这个约束。
    /// </summary>
    private string BuildUrl(string path)
    {
        var baseUrl = _settings.BaseUrl.TrimEnd('/');
        return baseUrl + (path.StartsWith('/') ? path : "/" + path);
    }

    /// <summary>
    /// 把网络层异常翻译成人看得懂的话。
    ///
    /// 【为什么值得为错误写这么多字】
    /// "连不上服务器"和"token 填错了"是两种完全不同的问题，
    /// 但如果都显示成"请求失败"，你就得自己去猜是哪一种。
    /// 排查成本几乎全部花在"到底是哪里错了"上，所以错误信息必须指名道姓。
    /// </summary>
    private string DescribeConnectionError(Exception ex)
    {
        if (ex is TaskCanceledException)
        {
            return $"请求超时。AI 服务地址是 {_settings.BaseUrl}，确认服务在跑，且这个地址能访问。";
        }

        return $"连不上 AI 服务（{_settings.BaseUrl}）。服务没启动，或者地址不对。";
    }

    /// <param name="tokenSent">
    /// 本次请求实际带上的 token。用它区分「根本没配」和「配错了」——
    /// 这两件事界面上都表现为 401，但排查方向完全不同。
    /// </param>
    private static string ExplainStatus(int statusCode, string body, string? tokenSent)
    {
        // 后端对几种情况返回的是明确的中文提示，原样展示比二次包装更准确。
        var serverMessage = TryReadError(body);

        return statusCode switch
        {
            //
            // 【为什么 401 要再分两种说法】
            // token 为空时，上面那段代码压根不会带上认证头，服务端照样返回 401。
            // 如果这时只说"token 不对"，用户会去反复比对两边的值，
            // 而实际问题是**客户端压根没读到配置**（比如种子文件路径不对、字段名大小写不匹配）。
            // "没配"和"配错"的下一步动作完全不同：前者去查配置文件，后者去比对值。
            //
            401 when string.IsNullOrWhiteSpace(tokenSent) =>
                "客户端没有配置 token。检查 F:\\DayManager\\data\\client.json 里有没有 token 字段，"
                + "以及它是否被真正读到了。",

            401 => "token 不对。客户端填的令牌要和 AI 服务的 appsettings.Local.json 里的 Auth:Token 完全一致，"
                   + "注意别多复制了空格或换行。",

            403 => "没有权限。" + serverMessage,
            503 => "服务器还没配好：" + serverMessage,
            502 or 504 => "服务连 AI 供应商失败：" + serverMessage,
            _ => $"服务器返回 {statusCode}。{serverMessage}"
        };
    }

    private static string TryReadError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                return err.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // 响应体不是 JSON（比如上游直接返回了一段 HTML），
            // 那就没什么可读的，返回空串。
        }

        return string.Empty;
    }

    /// <summary>AI 关于用户的记忆（语义条目）。拉不到就返回空列表，别让时间页挂掉。</summary>
    public async Task<List<MemoryDto>> GetMemoriesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/api/memories"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new List<MemoryDto>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var list = JsonSerializer.Deserialize<List<MemoryDto>>(json, ReadOpts);
            return list ?? new List<MemoryDto>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new List<MemoryDto>();
        }
    }

    /// <summary>删一条记忆（软删）。</summary>
    public async Task<bool> DeleteMemoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUrl($"/api/memories/{id}"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// 让后端给一份最新的「它现在眼里的你」摘要（2026-12-23 记忆轮）。
    ///
    /// 【谁保证新鲜】后端：条目签名没变就直接回已存的那份；变了 / 还没有才调模型重算。
    /// 客户端只负责问一句、把拿到的结果交给界面，不自己判断要不要重算。
    ///
    /// 【返回值的三种情况】
    /// - 非空字符串：最新的摘要（后端已写进 PolicyKeys.AiMemorySummary，下次读缓存就是它）；
    /// - ""：后端明确说现在没有摘要（比如一条记忆都没有 / 没配密钥且从未生成过）→ 界面把摘要区藏起来；
    /// - null：这次没拿到（网络失败 / 非 2xx / 返回体不合法）→ 调用方保持当前显示，静默，不弹错。
    /// </summary>
    public async Task<string?> RefreshMemorySummaryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/memories/summary"))
            {
                Content = JsonContent.Create(new { ai = AiPayload() }, options: JsonOpts)
            };

            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);

            return doc.RootElement.TryGetProperty("summary", out var node) && node.ValueKind == JsonValueKind.String
                ? node.GetString() ?? string.Empty
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // 摘要是锦上添花：拿不到就保留缓存里的那份，不打断我页的加载。
            return null;
        }
    }

    /// <summary>
    /// 手动触发一次记忆提炼（筛最近 N 天的对话）。冷启动、记忆为空时用。
    ///
    /// 返回 true = 后端 2xx 且没有明确说失败（成功形如 `{ ok: true, added }`，含"昨天没对话 / 提炼出 0 条"）；
    /// false = 连不上 / 非 2xx / 超时 / 2xx 但 body 里 `ok:false`。
    /// 每日首次自动蒸馏（DailyMemoryService）只在 true 时记「今天已整理」；
    /// 后端把「AI 调用失败 / 没配 key」映成 503/502，所以这个返回值就是"今天该不该记成功"的唯一判据。
    /// </summary>
    public async Task<bool> DistillMemoriesAsync(int days = 7, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/memories/distill"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            request.Content = JsonContent.Create(new { days, ai = AiPayload() }, options: JsonOpts);

            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                using var doc = JsonDocument.Parse(body);
                // 2xx 且 ok 不是 false 才算成功（没有 ok 字段的旧响应也按 2xx 算成功）。
                return !doc.RootElement.TryGetProperty("ok", out var okNode)
                    || okNode.ValueKind != JsonValueKind.False;
            }
            catch (JsonException)
            {
                // 2xx 但 body 不是 JSON：按 HTTP 成功算（不因为解析不了就把一次已成功的请求判失败）。
                return true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>把文件上传给后端解析成纯文本（读文件：pdf / docx / 纯文本）。解析失败返回 null。</summary>
    public async Task<string?> ExtractTextAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/documents/extract-text"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            var form = new MultipartFormDataContent();
            var fileContent = new StreamContent(fileStream);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, "file", fileName);
            request.Content = form;

            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private static AiReply ParseReply(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            {
                return AiReply.Fail(0, "AI 返回的内容里没有 choices 字段，可能响应格式变了。");
            }

            var message = choices[0].GetProperty("message");

            return new AiReply
            {
                Success = true,
                Content = message.GetProperty("content").GetString() ?? string.Empty,
                Model = root.TryGetProperty("model", out var m) ? m.GetString() : null,
                TotalTokens = root.TryGetProperty("usage", out var u)
                    && u.TryGetProperty("total_tokens", out var t)
                        ? t.GetInt32()
                        : null
            };
        }
        catch (JsonException ex)
        {
            return AiReply.Fail(0, $"解析 AI 返回内容失败：{ex.Message}");
        }
    }
}
