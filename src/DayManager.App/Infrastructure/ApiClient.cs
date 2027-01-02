using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DayManager.App.Modules.Settings;
using DayManager.Core.Modules.Proactive;

namespace DayManager.App.Infrastructure;

/// <summary>
/// 跟自己的后端说话的客户端。
///
/// 【为什么 AI 请求不能由客户端直连 DeepSeek（这条仍然成立）】
/// 早期设想是把 key 打进客户端：安装包可以被反编译，任何写在里面的字符串
/// ——哪怕加密了，因为解密逻辑也在包里——都等同于公开。所以客户端只跟自己的后端说话。
///
/// 【但"密钥只存在服务端"这条已经不成立了，现在的规矩是这样】
/// 服务端自己的配置文件里现在**不放密钥**（放了就等于随分发包送人）。
/// 使用者在自己的界面里填他自己的那把，存进系统凭据区，
/// 由这里随每次请求带给本机后端；后端取出来用一次，不写盘、不打日志。
/// 要发给别人时，程序目录里干净得像刚出厂。
/// </summary>
public sealed partial class ApiClient : IAiBackendClient
{
    // 后端要求的认证头名字，必须与服务端 AuthOptions.HeaderName 一致。
    private const string TokenHeader = "X-DM-Token";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly ServerSettings _settings;
    private readonly AiSettings _ai;

    public ApiClient(HttpClient http, ServerSettings settings, AiSettings ai)
    {
        _http = http;
        _settings = settings;
        _ai = ai;
    }

    /// <summary>
    /// 每次请求带上使用者自己的密钥（没填就带 null，让服务端用它自己那份配置）。
    ///
    /// 【为什么是随请求带而不是"启动时上报一次存服务端"】
    /// 服务端一旦把密钥存下来，它就又回到了"某个文件里躺着一把钥匙"的状态，
    /// 而那个文件下一次打包就会被人拷走。随请求带、用完即弃，
    /// 服务端磁盘上从头到尾没有它。
    ///
    /// 【为什么这样做没有额外风险】
    /// 链路是本机回环（127.0.0.1），不出网卡。
    /// </summary>
    /// <summary>填了密钥才算配好。</summary>
    public bool HasKey => _ai.HasKey;

    private object? AiPayload() =>
        _ai.HasKey
            ? new
            {
                apiKey = _ai.ApiKey,
                baseUrl = string.IsNullOrWhiteSpace(_ai.BaseUrl) ? null : _ai.BaseUrl,
                model = string.IsNullOrWhiteSpace(_ai.Model) ? null : _ai.Model
            }
            : null;

    private object? ReasoningAiPayload()
    {
        var r = _ai.ResolveForRole(DayManager.Core.Modules.Chat.AiModelRole.StrongReasoning);
        return string.IsNullOrWhiteSpace(r.ApiKey)
            ? null
            : new
            {
                apiKey = r.ApiKey,
                baseUrl = string.IsNullOrWhiteSpace(r.BaseUrl) ? null : r.BaseUrl,
                model = string.IsNullOrWhiteSpace(r.Model) ? null : r.Model
            };
    }

    public async Task<AiReply> TestReasoningChatAsync(CancellationToken ct = default)
    {
        var payload = new ChatRequestDto
        {
            Messages = new List<ChatMessageDto> { ChatMessageDto.User("只回一个字：好") },
            Ai = ReasoningAiPayload() ?? AiPayload(),
            JsonMode = false,
            MaxTokens = 8,
            ModelRole = "reasoning"
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/chat"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return AiReply.Fail((int)resp.StatusCode, ExplainStatus((int)resp.StatusCode, body, _settings.Token));
            }

            return ParseReply(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return AiReply.Fail(0, DescribeConnectionError(ex));
        }
    }

    /// <summary>识别截图是否为群通知/课程/待办/DDL 清单；若是则返回可编辑碎片草稿，若为报错截图/普通图则返回 isScheduleNotice=false。</summary>
    public async Task<(bool IsScheduleNotice, List<DayManager.Core.Modules.Chat.FragmentDraftItem> Drafts)> ExtractImageFragmentsAsync(
        byte[] imageBytes,
        string imageMime = "image/png",
        CancellationToken ct = default)
    {
        var empty = new List<DayManager.Core.Modules.Chat.FragmentDraftItem>();
        if (imageBytes is null || imageBytes.Length == 0) return (false, empty);

        var todayStr = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        var prompt = $$"""
            判断这张图片是不是「群通知 / 课程表 / 作业清单 / 待办 / 活动 DDL 通知」。
            如果是报错截图、代码、聊天吐槽、照片或非日程通知，返回 {"isScheduleNotice":false,"drafts":[]}。
            如果是日程/作业/待办通知，提取每条待办并严格输出 JSON：
            {"isScheduleNotice":true,"drafts":[{"title":"简短标题","dateText":"yyyy-MM-dd(未知可空，参考今天 {{todayStr}})","timeText":"HH:mm(未知可空)","convertToPromise":false}]}
            """;

        var payload = new
        {
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = prompt,
                    imageUrls = new[] { $"data:{imageMime};base64,{Convert.ToBase64String(imageBytes)}" }
                }
            },
            jsonMode = true,
            maxTokens = 800,
            ai = AiPayload()
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/chat"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };
            AttachAuth(req);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return (false, empty);

            var reply = ParseReply(await resp.Content.ReadAsStringAsync(ct));
            if (!reply.Success || string.IsNullOrWhiteSpace(reply.Content)) return (false, empty);

            using var doc = JsonDocument.Parse(reply.Content);
            var root = doc.RootElement;
            var isNotice = root.TryGetProperty("isScheduleNotice", out var n) && n.GetBoolean();
            if (!isNotice || !root.TryGetProperty("drafts", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return (false, empty);
            }

            var drafts = new List<DayManager.Core.Modules.Chat.FragmentDraftItem>();
            foreach (var el in arr.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(title)) continue;
                drafts.Add(new DayManager.Core.Modules.Chat.FragmentDraftItem
                {
                    Selected = true,
                    Title = title,
                    DateText = el.TryGetProperty("dateText", out var d) ? d.GetString()?.Trim() ?? string.Empty : string.Empty,
                    TimeText = el.TryGetProperty("timeText", out var tm) ? tm.GetString()?.Trim() ?? string.Empty : string.Empty,
                    ConvertToPromise = el.TryGetProperty("convertToPromise", out var cp) && cp.GetBoolean()
                });
            }

            return (drafts.Count > 0, drafts);
        }
        catch
        {
            return (false, empty);
        }
    }

    /// <summary>
    /// 探测后端在不在，顺便问到 AI 是否已经配好。
    ///
    /// 【为什么启动时就要探测一次】
    /// 否则用户要等到真的去点 AI 功能才发现"服务器没开"，
    /// 那时他已经输入完一整段任务描述了。早一秒知道，少一次挫败。
    /// </summary>
    public async Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // 【为什么探测要用单独的短超时，而不是直接用 HttpClient 上那个长的】
            // HttpClient 的超时是实例级的，为了迁就 AI 那种要跑一两分钟的请求，
            // 它被设成了 200 秒。如果探测也用这个值，服务器没开的时候
            // 界面会卡住三分多钟才有反应——那和崩溃没什么区别。
            // CreateLinkedTokenSource 的做法是：外部取消 或 内部 3 秒到点，哪个先来算哪个。
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/api/health"));
            using var response = await _http.SendAsync(request, timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                return HealthResult.Fail($"服务器返回 {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // TryGetProperty 而不是直接索引：后端以后可能调整字段，
            // 直接索引遇到字段不存在会抛异常，把一次探测变成一次崩溃。
            return new HealthResult
            {
                Ok = true,
                AiReady = root.TryGetProperty("aiReady", out var ready) && ready.GetBoolean(),
                Provider = root.TryGetProperty("aiProvider", out var p) ? p.GetString() : null,
                Model = root.TryGetProperty("aiModel", out var m) ? m.GetString() : null
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return HealthResult.Fail(DescribeConnectionError(ex));
        }
        catch (JsonException ex)
        {
            return HealthResult.Fail($"服务器返回的内容不是合法 JSON：{ex.Message}");
        }
    }

    /// <summary>
    /// 发一轮对话给 AI。
    /// </summary>
    /// <param name="jsonMode">
    /// 要求模型只返回严格的 JSON。
    /// 【什么时候用】后面做"任务拆解"时必须开：模型自由发挥的话会返回
    /// "好的，这是我的建议：……"外加一段 JSON，客户端根本没法可靠解析。
    /// 开了这个开关后，输出由上游机制保证是合法 JSON，比在提示词里恳求它可靠得多。
    /// </param>
    /// <param name="maxTokens">
    /// 【这里有个已经踩过的坑】DeepSeek V4 系列会先消耗 token 做推理（响应里有 reasoning_tokens 字段）。
    /// 这个值给小了，token 全被推理吃掉，结果是"HTTP 200 但内容是空的"，既不报错也没有答案。
    /// 所以要求长输出（比如拆解结果）时必须给足，宁可多给也不要卡在临界值。
    /// </param>
    public async Task<AiReply> ChatAsync(
        IReadOnlyList<ChatMessageDto> messages,
        bool jsonMode = false,
        double? temperature = null,
        int? maxTokens = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new ChatRequestDto
        {
            Messages = messages.ToList(),
            Ai = AiPayload(),
            JsonMode = jsonMode,
            Temperature = temperature,
            MaxTokens = maxTokens
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/chat"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };

            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return AiReply.Fail(
                    (int)response.StatusCode,
                    ExplainStatus((int)response.StatusCode, body, _settings.Token));
            }

            return ParseReply(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return AiReply.Fail(0, DescribeConnectionError(ex));
        }
    }

    /// <summary>
    /// 跟 AI 聊一轮，并且让它真的动手改数据。
    ///
    /// 【和 ChatAsync 的区别】
    /// ChatAsync 只是"问一句话、拿回一段文字"，AI 说什么都不会影响数据。
    /// 这个接口走的是后端的 /api/ai/agent：AI 除了回话，还可以声明一组动作
    /// （新建 / 改状态 / 改期 / 改名 / 删除），后端真的执行，并且整批留痕可撤。
    /// 这是"AI 能管理软件里所有内容"真正落地的地方。
    ///
    /// 【为什么还是乐观更新，不做事前确认】
    /// 之前定过（需求 D4 相关）：改完直接生效 + 告诉你改了什么 + 随时可撤。
    /// 每改一条都先弹一次确认，用起来会像在填审批单，
    /// 而正在逃避的人最受不了的就是多一道手续。
    /// </summary>
    /// <param name="today">
    /// 你正看着哪一天。AI 眼里的"今天"必须和你屏幕上一致，
    /// 否则会出现"我说明天的事，它去改了今天"这种错位。
    /// </param>
    public async Task<AgentTurn> AgentAsync(
        IReadOnlyList<ChatMessageDto> messages,
        DateOnly? today = null,
        byte[]? imageBytes = null,
        string imageMime = "image/png",
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            // createdAt 随每条历史带过去：后端要用它算「隔了多久 / 是不是跨了一夜」，
            // 由代码算好再喂给模型，而不是让它自己从「现在 HH:mm」去推。
            messages = messages.Select(x => new
            {
                role = x.Role,
                content = x.Content,
                createdAt = x.CreatedAt
            }).ToList(),
            today = today?.ToString("yyyy-MM-dd"),

            // 本轮附的图片（2026-12-14「+」截图/粘贴/选图片）：图片字节 → data URL。
            // 只随这一轮发出去，不进对话记录；后端会把图片挂在最后一条 user 消息上，
            // 并自动改用支持看图的 deepseek-flash。
            // MIME 跟着来：剪贴板位图是重编码后的 PNG，选的图片文件保持原格式（jpg/png/webp/gif）。
            images = imageBytes is null || imageBytes.Length == 0
                ? null
                : new[] { $"data:{imageMime};base64,{Convert.ToBase64String(imageBytes)}" },
            ai = AiPayload(),
            reasoningAi = ReasoningAiPayload()
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/agent"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };

            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return AgentTurn.Fail(
                    ExplainStatus((int)response.StatusCode, body, _settings.Token));
            }

            return ParseAgentTurn(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return AgentTurn.Fail(DescribeConnectionError(ex));
        }
    }

    /// <summary>
    /// 让 AI 主动说一句话。**没有人提问**，是客户端判断"该开口了"之后调的。
    /// </summary>
    /// <param name="kind">场合：morning / before / evening / lowrate / nudge / focus。</param>
    /// <param name="itemId">场合为 before 时，是那一条的 id。</param>
    /// <param name="today">你正看着哪一天。</param>
    /// <param name="nudge">场合为 nudge（娱乐干预）时的现场：在刷什么、这一段刷了多久。</param>
    /// <param name="focus">场合为 focus（专注到点）时的现场：刚做了哪一件、这一轮多长。</param>
    public async Task<ProactiveReply> ProactiveAsync(
        string kind,
        Guid? itemId,
        DateOnly? today,
        NudgeRequest? nudge = null,
        FocusFinishRequest? focus = null,
        string? delegationContent = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            kind,
            itemId,
            today = today?.ToString("yyyy-MM-dd"),
            appName = nudge?.AppName,
            continuousMinutes = nudge?.ContinuousMinutes,
            focusTitle = focus?.ItemTitle,
            focusMinutes = focus?.Minutes,
            delegationContent,
            ai = AiPayload()
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/proactive"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };

            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return ProactiveReply.Fail(ExplainStatus((int)response.StatusCode, body, _settings.Token));
            }

            return ParseProactive(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return ProactiveReply.Fail(DescribeConnectionError(ex));
        }
    }

    private static ProactiveReply ParseProactive(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var ok = root.TryGetProperty("ok", out var okNode) && okNode.GetBoolean();

            return new ProactiveReply
            {
                Ok = ok,
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                Text = root.TryGetProperty("text", out var x) ? x.GetString() ?? "" : "",
                ItemId = root.TryGetProperty("itemId", out var p) && p.ValueKind == JsonValueKind.String
                    && Guid.TryParse(p.GetString(), out var picked) ? picked : null,
                Error = root.TryGetProperty("error", out var e) ? e.GetString() : null
            };
        }
        catch (JsonException ex)
        {
            return ProactiveReply.Fail($"服务器返回的内容不是合法 JSON：{ex.Message}");
        }
    }

    /// <summary>
    /// 让 AI 把超过 20 字的标题拆成「短标题 + 备注」。只拿建议，不改库——用户逐条确认后由客户端自己改。
    /// </summary>
    public async Task<TitleTidyResult> TidyTitlesAsync(
        IReadOnlyList<(Guid Id, string Title, string? Notes)> items,
        CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            items = items.Select(x => new { id = x.Id, title = x.Title, notes = x.Notes }).ToList(),
            ai = AiPayload()
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/api/ai/tidy-titles"))
            {
                Content = JsonContent.Create(payload, options: JsonOpts)
            };

            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return TitleTidyResult.Fail(ExplainStatus((int)response.StatusCode, body, _settings.Token));
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var ok = !root.TryGetProperty("ok", out var okNode) || okNode.GetBoolean();
            var error = root.TryGetProperty("error", out var errNode) ? errNode.GetString() : null;
            var list = new List<TitleTidyProposalDto>();

            if (root.TryGetProperty("proposals", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                {
                    if (p.TryGetProperty("id", out var idNode)
                        && Guid.TryParse(idNode.GetString(), out var id)
                        && p.TryGetProperty("title", out var tNode))
                    {
                        list.Add(new TitleTidyProposalDto
                        {
                            Id = id,
                            Title = tNode.GetString() ?? string.Empty,
                            Notes = p.TryGetProperty("notes", out var nNode) ? nNode.GetString() : null
                        });
                    }
                }
            }

            return new TitleTidyResult { Ok = ok, Error = error, Proposals = list };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return TitleTidyResult.Fail(DescribeConnectionError(ex));
        }
        catch (JsonException ex)
        {
            return TitleTidyResult.Fail($"解析后端返回内容失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 最近有哪些 AI 的改动可以撤销。
    /// </summary>
    public async Task<List<UndoBatchDto>> GetUndoableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/api/undo"));
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new List<UndoBatchDto>();
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var list = JsonSerializer.Deserialize<List<UndoBatchDto>>(json, ReadOpts);
            return list ?? new List<UndoBatchDto>();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            // 撤销列表拉不到，不该让整个对话页挂掉——它只是角落里的一个入口。
            return new List<UndoBatchDto>();
        }
    }

    /// <summary>
    /// 撤销 AI 的某一批改动。
    /// </summary>
    /// <param name="force">
    /// 冲突时是否强行覆盖。默认不强行：
    /// 目标在这之后又被改过时，先告诉用户，让他自己决定，而不是默默抹掉后来的改动。
    /// </param>
    public Task<UndoOutcome> UndoAsync(Guid batchId, bool force = false,
        CancellationToken cancellationToken = default) =>
        UndoAsync(batchId, force, skipConflicts: false, cancellationToken);

    public async Task<UndoOutcome> UndoAsync(Guid batchId, bool force, bool skipConflicts,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var query = new List<string>();
            if (force) query.Add("force=true");
            if (skipConflicts) query.Add("skipConflicts=true");
            var url = BuildUrl($"/api/undo/{batchId}") + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(_settings.Token))
            {
                request.Headers.Add(TokenHeader, _settings.Token);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new UndoOutcome
                {
                    Message = ExplainStatus((int)response.StatusCode, body, _settings.Token)
                };
            }

            return JsonSerializer.Deserialize<UndoOutcome>(body, ReadOpts) ?? new UndoOutcome();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new UndoOutcome { Message = DescribeConnectionError(ex) };
        }
    }

}
