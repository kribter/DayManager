namespace DayManager.App.Modules.Settings;

/// <summary>
/// 使用者的 AI 密钥（以及可选的接口地址、模型）。
///
/// 【为什么要有这个东西】
/// 这个软件是要能发给别人用的。密钥如果只能写进服务端的配置文件，
/// 分发出去的包里就得带着我自己那把——别人拿来直接烧我的额度。
/// 让每个人在自己的界面里填自己的密钥，随每次请求带给本机后端，
/// 服务端用完即弃、不写盘，才是"发出去但不送凭据"的唯一做法。
///
/// 【为什么存 Preferences 而不是 data/ 下的配置文件】
/// Preferences 在 Windows 上落在注册表（用户目录），Android 上是 SharedPreferences，
/// 都不在安装目录里。这一点是刚性的：一旦把密钥写进 <c>data/</c> 或
/// <c>appsettings.Local.json</c> 这类随程序目录一起走的文件，
/// "打包发给朋友"这个动作就等于把密钥复制了一份给他。
///
/// 【为什么不加密】
/// 加密只是把问题转移：密钥环的管理员还是本机上的这个程序，
/// 而能读到注册表的人本来就能读到进程内存。Windows 上它受用户会话保护——
/// 同一台机器上的另一个账户读不到。这个软件是单人自用，这个强度是够的。
/// </summary>
public sealed class AiSettings
{
    private const string KeyApiKey = "ai.apiKey";
    private const string KeyBaseUrl = "ai.baseUrl";
    private const string KeyModel = "ai.model";
    private const string KeyReasoningApiKey = "ai.reasoning.apiKey";
    private const string KeyReasoningBaseUrl = "ai.reasoning.baseUrl";
    private const string KeyReasoningModel = "ai.reasoning.model";

    /// <summary>
    /// 默认接口地址。后端 ApplyAiDefaults 会给留空的请求兜底，
    /// 这里给出一份只是为了让重试。
    /// </summary>
    public const string DefaultBaseUrl = "https://api.deepseek.com";

    /// <summary>
    /// 默认模型：deepseek-flash（DeepSeek 现行主推，支持图文）。
    /// 旧名 deepseek-chat / deepseek-reasoner 已被 DeepSeek 宣布停用，不再当默认。
    /// </summary>
    public const string DefaultModel = "deepseek-flash";

    public string ApiKey { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = DefaultBaseUrl;

    public string Model { get; set; } = DefaultModel;

    /// <summary>Phase 4 · P4-4：可选强推理模型配置（留空则无缝复用日常快模型）。</summary>
    public string ReasoningApiKey { get; set; } = string.Empty;
    public string ReasoningBaseUrl { get; set; } = string.Empty;
    public string ReasoningModel { get; set; } = string.Empty;

    public DayManager.Core.Modules.Chat.ModelEndpointConfig ResolveForRole(DayManager.Core.Modules.Chat.AiModelRole role) =>
        DayManager.Core.Modules.Chat.ModelRouter.Resolve(
            role,
            new DayManager.Core.Modules.Chat.ModelEndpointConfig(BaseUrl, ApiKey, Model),
            new DayManager.Core.Modules.Chat.ModelEndpointConfig(ReasoningBaseUrl, ReasoningApiKey, ReasoningModel));

    /// <summary>填了密钥才算配好。没配时界面要明确指路，不能让人对着一个转圈的对话框猜。</summary>
    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    public static AiSettings Load()
    {
        var apiKey = Preferences.Default.Get(KeyApiKey, string.Empty);
        var baseUrl = Preferences.Default.Get(KeyBaseUrl, DefaultBaseUrl);
        var model = Preferences.Default.Get(KeyModel, DefaultModel);

        // 【旧模型名自动迁一下】deepseek-chat / deepseek-reasoner 是 DeepSeek 已宣布停用的旧别名
        // （现在靠服务端静默兜底才能用；哪天兜底撤了就 400）。只对 DeepSeek 官方地址迁——
        // 别家代理完全可能真有一个叫 deepseek-chat 的模型，不能替人家改名。
        if (IsDeepSeekHost(baseUrl) && model is "deepseek-chat" or "deepseek-reasoner")
        {
            model = DefaultModel;
        }

        return new AiSettings
        {
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            Model = model,
            ReasoningApiKey = Preferences.Default.Get(KeyReasoningApiKey, string.Empty),
            ReasoningBaseUrl = Preferences.Default.Get(KeyReasoningBaseUrl, string.Empty),
            ReasoningModel = Preferences.Default.Get(KeyReasoningModel, string.Empty)
        };
    }

    private static bool IsDeepSeekHost(string? baseUrl) =>
        baseUrl?.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase) == true;

    public void Save()
    {
        Preferences.Default.Set(KeyApiKey, ApiKey);
        Preferences.Default.Set(KeyBaseUrl, BaseUrl);
        Preferences.Default.Set(KeyModel, Model);
        Preferences.Default.Set(KeyReasoningApiKey, ReasoningApiKey);
        Preferences.Default.Set(KeyReasoningBaseUrl, ReasoningBaseUrl);
        Preferences.Default.Set(KeyReasoningModel, ReasoningModel);
    }

    /// <summary>
    /// 界面上显示用：只留头尾，中间打码。
    ///
    /// 【为什么不在日志或任何持久化输出里用这个方法】
    /// 它是给眼睛看的。任何"方便排查"的打印一旦带上密钥原文，
    /// 日志就成了新的泄露点——这个软件已经把"不打密钥"定成硬规矩，别破例。
    /// </summary>
    public static string Mask(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length <= 8)
        {
            return string.Empty;
        }

        return key[..6] + "…" + key[^4..];
    }
}
