using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Chat;

namespace DayManager.App.Platforms.Windows;

/// <summary>
/// 对话「+」的 Windows 实现：剪贴板 / 系统截图 → PNG 字节（2026-12-14，第二版：直接传图）。
///
/// 【为什么不再本地 OCR】
/// DeepSeek 的 `deepseek-flash` 支持图文混合输入；直接看图比 Windows OCR 准得多
/// （本地 OCR 实测会把「作业」认成「亻乍业」、「章」认成「童」）。所以这里只负责
/// "把图拿到手、统一成 PNG"，识别交给模型。
///
/// 【截图怎么截】
/// 不自绘框选：调系统的 `ms-screenclip:`（Win+Shift+S 那个浮层）。用户框选完，
/// 图片会进剪贴板——正是我们从剪贴板读图的那条路径。
/// 用 `GetClipboardSequenceNumber` 判断"剪贴板变了"（= 截图确实进来了）；
/// 用户按 Esc 取消 → 序号不变 → 超时返回 null。
///
/// 【为什么统一重编码成 PNG】
/// 剪贴板里的图片可能是各种格式（PNG / DIB / BMP…），而模型只认 JPEG/PNG/GIF/WebP。
/// 统一用 BitmapDecoder 解、BitmapEncoder 编成 PNG，顺便把超过 1600px 的图等比缩小——
/// 模型看图时本来就会缩到 ~1300×1300 总像素，传原图只是白占带宽。
///
/// 【为什么用 BeginInvokeOnMainThread + TaskCompletionSource 包一层】
/// WinRT 的剪贴板 API 要在 UI 线程（STA）上调；而这里的方法会被后台异步流程 await。
/// 包装之后，调用方拿到的是普通 Task，不需要关心线程。
/// </summary>
public sealed class WindowsChatAttachmentService : IChatAttachmentService
{
    /// <summary>最多等用户框选多久（毫秒）。按 Esc 取消时剪贴板不变，只能靠超时收场。</summary>
    private const int ScreenshotTimeoutMs = 30_000;

    /// <summary>图片最大边长（像素）；超过就等比缩。模型侧本就会缩到约 1300×1300。</summary>
    private const uint MaxSide = 1600;

    /// <summary>复制的图片文件上限（字节）。模型单图上限 32MiB，请求体 48MiB；留出 base64 膨胀余量。</summary>
    private const int MaxFileBytes = 12 * 1024 * 1024;

    /// <summary>认得出的图片扩展名 → MIME（模型支持 JPEG / PNG / GIF / WebP）。</summary>
    private static readonly Dictionary<string, string> ImageMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif"
    };

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public Task<ChatImageAttachment?> ReadClipboardImageAsync(CancellationToken ct = default) =>
        ReadClipboardImageOnUiAsync();

    public async Task<ChatImageAttachment?> CaptureScreenshotAsync(CancellationToken ct = default)
    {
        try
        {
            var before = GetClipboardSequenceNumber();

            Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true });

            var changed = false;

            for (var waited = 0; waited < ScreenshotTimeoutMs && !ct.IsCancellationRequested; waited += 500)
            {
                await Task.Delay(500, ct);

                // 剪贴板序号变了 = 用户框选完了（或复制了别的东西）。
                if (GetClipboardSequenceNumber() != before)
                {
                    changed = true;
                    break;
                }
            }

            if (!changed)
            {
                return null;
            }

            // 等系统把图片数据放完整，再读。
            await Task.Delay(250, ct);

            return await ReadClipboardImageOnUiAsync();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("截图", ex);
            return null;
        }
    }

    /// <summary>
    /// 读剪贴板里的图片：
    /// ① 位图（截图 / 复制图片）→ 重编码成 PNG（≤1600px）；
    /// ② 复制的图片文件（资源管理器里 Ctrl+C 一张 png/jpg…）→ 原文件字节（≤12MB）。
    /// 都没有 → null。
    /// </summary>
    private static Task<ChatImageAttachment?> ReadClipboardImageOnUiAsync() =>
        OnUiThreadAsync(async () =>
        {
            try
            {
                var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

                if (content.Contains(StandardDataFormats.Bitmap))
                {
                    var reference = await content.GetBitmapAsync();
                    using var stream = await reference.OpenReadAsync();

                    return await ToPngAsync(stream);
                }

                // 资源管理器里复制一张图片文件：剪贴板里是 StorageItems，不是位图。
                if (content.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await content.GetStorageItemsAsync();
                    var file = items.OfType<global::Windows.Storage.StorageFile>().FirstOrDefault(f =>
                        ImageMimes.ContainsKey(Path.GetExtension(f.Name)));

                    if (file is not null)
                    {
                        var properties = await file.GetBasicPropertiesAsync();

                        if (properties.Size == 0 || properties.Size > MaxFileBytes)
                        {
                            return null;
                        }

                        using var stream = await file.OpenReadAsync();
                        var bytes = await ReadAllBytesAsync(stream);

                        return bytes.Length == 0
                            ? null
                            : new ChatImageAttachment(bytes, ImageMimes[Path.GetExtension(file.Name)]);
                    }
                }

                return null;
            }
            catch (Exception ex)
            {
                CrashLogger.Write("读剪贴板图片", ex);
                return null;
            }
        });

    /// <summary>把任意剪贴板图片流解码并重编码成 PNG（必要时缩到 MaxSide 以内）。</summary>
    private static async Task<ChatImageAttachment?> ToPngAsync(IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);

        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;

        if (width == 0 || height == 0)
        {
            return null;
        }

        if (width > MaxSide || height > MaxSide)
        {
            var scale = Math.Min((double)MaxSide / width, (double)MaxSide / height);
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Floor(width * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Floor(height * scale))
            };

            using var scaled = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            return await EncodePngAsync(scaled);
        }

        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        return await EncodePngAsync(bitmap);
    }

    private static async Task<ChatImageAttachment?> EncodePngAsync(SoftwareBitmap bitmap)
    {
        using var output = new InMemoryRandomAccessStream();

        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        output.Seek(0);

        var bytes = await ReadAllBytesAsync(output);

        return bytes.Length == 0 ? null : new ChatImageAttachment(bytes, "image/png");
    }

    private static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream)
    {
        var size = (uint)stream.Size;
        var buffer = new byte[size];

        if (size == 0)
        {
            return buffer;
        }

        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(size);
        reader.ReadBytes(buffer);

        return buffer;
    }

    private static Task<T> OnUiThreadAsync<T>(Func<Task<T>> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            try
            {
                tcs.TrySetResult(await action());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }
}
