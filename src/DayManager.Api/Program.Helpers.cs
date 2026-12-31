using DayManager.Core.Common;

namespace DayManager.Api;

/// <summary>
/// 端点层的小工具。
/// </summary>
internal static class EndpointHelpers
{
    /// <summary>请求里的状态文字 → 枚举。认不出来返回 null，由调用方报 400。</summary>
    internal static DayManager.Core.Enums.ItemStatus? ParseStatus(string? text) =>
        SpokenDateTime.ParseItemStatus(text);
}
