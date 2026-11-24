using System.Net.Http.Headers;
using System.Net.Http.Json;
using DayManager.Api.Options;
using DayManager.Core.Ai;
using Microsoft.Extensions.Options;

namespace DayManager.Api.Services;

/// <summary>
/// 联网搜索：把一句查询词变成「带出处的事实片段」，回喂给模型。
///
/// 【为什么它返回的是一段文字，而不是结构化对象】
/// 搜索的唯一用途是「模型在拆大事之前想查真实信息」。查回来的东西
/// 下一步就是塞进 prompt 让模型读，所以直接拼成它看得懂的字最省事——
/// 标题 + 网址 + 摘要，网址让它能「据 XX」说、用户也能点开核实。
///
/// 【为什么支持三家搜索源】
/// 默认 DeepSeek 官方 Search 接口（/v1/tools/search）：复用聊天的同一个 key，
/// 不用再单独配博查/Tavily。也留了 bocha / tavily 的旧实现，改配置就能切。
/// 三家都是「POST + Bearer + JSON 请求体」，但字段和返回结构不同，各写各的。
///
/// 【为什么失败不抛异常】
/// 搜索是加分项，不是地基。没配 key、超时、上游报错，一律返回一句
/// 「为什么没查到」给模型看，让它照自己知道的拆并在 reply 里说明。
/// </summary>
public sealed class WebSearchService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<SearchOptions> _options;
    private readonly ILogger<WebSearchService> _logger;

    public WebSearchService(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<SearchOptions> options,
        ILogger<WebSearchService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// 搜一次，返回给模型看的一段文字。
    /// chatKey 是聊天的 DeepSeek key，searchKey 是用户单独配的搜索 key（博查/Tavily 用）。
    /// provider 是 deepseek 时复用 chatKey；是 bocha/tavily 时用 searchKey 或服务端配置。
    /// </summary>
    public async Task<string> SearchAsync(string query, string? chatKey, string? searchKey, CancellationToken ct)
    {
        var opt = _options.CurrentValue;

        // DeepSeek 的 Search 接口复用聊天同一把 key；博查/Tavily 才是单独的 key。
        var isDeepseek = string.Equals(opt.Provider, "deepseek", StringComparison.OrdinalIgnoreCase);
        var key = isDeepseek
            ? chatKey
            : (string.IsNullOrWhiteSpace(searchKey) ? opt.ApiKey : searchKey);

        if (string.IsNullOrWhiteSpace(key))
        {
            return "（联网搜索没配 key，这次没查到。照你自己知道的拆，并在 reply 里说明这一部分可能不全。）";
        }

        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(opt.TimeoutSeconds <= 0 ? 15 : opt.TimeoutSeconds);

        var url = opt.BaseUrl.TrimEnd('/') + "/" + opt.SearchPath.TrimStart('/');

        var payload = BuildPayload(opt.Provider, query);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(httpRequest, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "联网搜索超时（{Timeout} 秒）", opt.TimeoutSeconds);
            return "（联网搜索超时，没查到。照你自己知道的拆，并在 reply 里说明。）";
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "联网搜索网络错误");
            return "（联网搜索连不上，没查到。照你自己知道的拆，并在 reply 里说明。）";
        }

        using (response)
        {
            // 明确按 UTF-8 解码：中文搜索结果全靠它，不依赖上游有没有写 charset。
            var bodyBytes = await response.Content.ReadAsByteArrayAsync(ct);
            var body = System.Text.Encoding.UTF8.GetString(bodyBytes);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("搜索上游返回 {StatusCode}", (int)response.StatusCode);
                return "（联网搜索没成功，没查到。照你自己知道的拆，并在 reply 里说明。）";
            }

            return Format(opt.Provider, body);
        }
    }

    private static Dictionary<string, object?> BuildPayload(string provider, string query)
    {
        // DeepSeek：query + count + need_content（summary 够模型读，正文不取，省 token）。
        if (string.Equals(provider, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?>
            {
                ["query"] = query,
                ["count"] = 5,
                ["need_content"] = false
            };
        }

        // 博查：query + summary + count。
        if (string.Equals(provider, "bocha", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?>
            {
                ["query"] = query,
                ["summary"] = true,
                ["count"] = 5
            };
        }

        // Tavily：query + search_depth + include_answer + max_results。
        return new Dictionary<string, object?>
        {
            ["query"] = query,
            ["search_depth"] = "basic",
            ["include_answer"] = true,
            ["max_results"] = 5
        };
    }

    private static string Format(string provider, string body)
    {
        if (string.Equals(provider, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return SearchResults.FormatDeepseek(body);
        }
        if (string.Equals(provider, "bocha", StringComparison.OrdinalIgnoreCase))
        {
            return SearchResults.FormatBocha(body);
        }
        return SearchResults.Format(body);
    }
}
