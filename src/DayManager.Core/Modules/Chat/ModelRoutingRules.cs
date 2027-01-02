namespace DayManager.Core.Modules.Chat;

/// <summary>Phase 4 · P4-4 双模型按需分层路由角色。</summary>
public enum AiModelRole
{
    /// <summary>日常快模型（支持多模态）：日常聊天、碎片解析、记忆整理与摘要。</summary>
    FastDaily = 0,

    /// <summary>强推理模型（可选，未配置时回退复用日常模型）：复杂拆解与 AI 自写/修复扩展代码。</summary>
    StrongReasoning = 1
}

/// <summary>单套模型端点配置（BaseUrl / ApiKey / Model）。</summary>
public sealed record ModelEndpointConfig(string? BaseUrl, string? ApiKey, string? Model)
{
    public bool HasAnyOverride =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        || !string.IsNullOrWhiteSpace(ApiKey)
        || !string.IsNullOrWhiteSpace(Model);
}

/// <summary>
/// 双模型按需分层路由器（Phase 4 · P4-4）：
/// - 未单独配置强推理模型时，无缝回退复用日常模型；
/// - 单独配置强推理模型后，日常聊天走快模型、AI 写/修扩展走强推理模型。
/// </summary>
public static class ModelRouter
{
    public static ModelEndpointConfig Resolve(
        AiModelRole role,
        ModelEndpointConfig daily,
        ModelEndpointConfig? reasoning = null)
    {
        if (role == AiModelRole.FastDaily || reasoning is null || !reasoning.HasAnyOverride)
        {
            return daily;
        }

        return new ModelEndpointConfig(
            BaseUrl: string.IsNullOrWhiteSpace(reasoning.BaseUrl) ? daily.BaseUrl : reasoning.BaseUrl.Trim(),
            ApiKey: string.IsNullOrWhiteSpace(reasoning.ApiKey) ? daily.ApiKey : reasoning.ApiKey.Trim(),
            Model: string.IsNullOrWhiteSpace(reasoning.Model) ? daily.Model : reasoning.Model.Trim());
    }
}
