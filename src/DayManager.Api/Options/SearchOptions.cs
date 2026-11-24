namespace DayManager.Api.Options;

/// <summary>
/// 联网搜索的配置，对应 appsettings.json 里的 "Search" 一节。
///
/// 【为什么搜索单独一套配置，而不是塞进 Ai】
/// 搜索和聊天走的是 DeepSeek 不同的接口（聊天是 /chat/completions，搜索是 /v1/tools/search），
/// 地址和超时各不相同，分开更清晰。默认走 DeepSeek 官方 Search 接口，
/// 复用同一个 API key（由客户端随请求带来），不用再单独配博查/Tavily 的 key。
/// </summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>搜索源：deepseek（默认）或 bocha / tavily。决定请求体格式和返回解析。</summary>
    public string Provider { get; set; } = "deepseek";

    /// <summary>例如 https://api.deepseek.com</summary>
    public string BaseUrl { get; set; } = "https://api.deepseek.com";

    /// <summary>搜索接口路径。</summary>
    public string SearchPath { get; set; } = "/v1/tools/search";

    /// <summary>
    /// API 密钥。默认走 DeepSeek 时**不需要**这里配 key——复用聊天那把 key，
    /// 由客户端随请求带来。只有切回 bocha / tavily 时才填这里。
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>请求超时（秒）。搜索通常 2~5 秒，给 15 秒够宽松。</summary>
    public int TimeoutSeconds { get; set; } = 15;
}
