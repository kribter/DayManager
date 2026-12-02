namespace DayManager.Api;

/// <summary>
/// 端点层的小工具。
///
/// 【为什么它不在 Program.cs 里当本地函数了】
/// 端点拆进 Program.Endpoints.*.cs 之后，本地函数就看不见了。
/// 这些是"请求文本 → 枚举"的翻译，不属于某一条接口，单独放一个文件最省事。
/// </summary>
internal static class EndpointHelpers
{
    /// <summary>请求里的状态文字 → 枚举。认不出来返回 null，由调用方报 400。</summary>
    internal static DayManager.Core.Enums.ItemStatus? ParseStatus(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "pending" => DayManager.Core.Enums.ItemStatus.Pending,
        "in_progress" => DayManager.Core.Enums.ItemStatus.InProgress,
        "done" => DayManager.Core.Enums.ItemStatus.Done,
        "skipped" => DayManager.Core.Enums.ItemStatus.Skipped,
        "abandoned" => DayManager.Core.Enums.ItemStatus.Abandoned,
        _ => null
    };
}
