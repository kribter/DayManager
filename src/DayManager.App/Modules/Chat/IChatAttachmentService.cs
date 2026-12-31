namespace DayManager.App.Modules.Chat;

/// <summary>往对话里附的一张图片（原始字节 + MIME 类型；模型支持 JPEG / PNG / GIF / WebP）。</summary>
public sealed record ChatImageAttachment(byte[] Bytes, string MimeType);

/// <summary>
/// 对话输入区「+」的两类"把图片拿进来"的能力：剪贴板 / 截图（2026-12-14）。
///
/// 【传图不靠本地 OCR】
/// DeepSeek 的 `deepseek-flash` 支持图文混合输入（image_url / base64），
/// 直接看图比本地 OCR 准得多——尤其截图里的排版、表格、笔画多的字、混排的中英文。
/// 所以这里只负责"拿到图片字节"，识别交给模型（后端发图时自动用 deepseek-flash）。
///
/// 【为什么做成接口】
/// 剪贴板 / 系统截图是 Windows 专属能力；对话 ViewModel 是共享代码，只对着接口说话。
/// 没有实现的平台（Android）注入 null，「+」菜单里就只剩「读文件」。
/// </summary>
public interface IChatAttachmentService
{
    /// <summary>
    /// 读剪贴板里的图片：截图/复制的位图 → PNG；复制的图片文件（资源管理器里 Ctrl+C）→ 原文件字节。
    /// 剪贴板里没有图片返回 null。
    /// </summary>
    Task<ChatImageAttachment?> ReadClipboardImageAsync(CancellationToken ct = default);

    /// <summary>
    /// 调系统截图（Win+Shift+S 那个框选浮层），截到的图返回 PNG；取消 / 超时返回 null。
    /// </summary>
    Task<ChatImageAttachment?> CaptureScreenshotAsync(CancellationToken ct = default);
}
