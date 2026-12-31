using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// 对话页在 Windows 上的那部分：把回车接到发送上。
///
/// 【为什么这个文件要单独放】
/// MAUI 的 Editor 是一个"多行输入框"，它在各平台上的原生控件完全不是一回事：
/// Windows 是 WinUI 的 TextBox，Android 是 EditText + ImeOptions。
/// "按回车做什么"这件事只能在原生那一层拦，没有跨平台写法。
/// 放进平台目录，MAUI 编译 Windows 版本时才带上它，Android 打包时不会碰到 WinUI 的类型。
///
/// 【为什么拦 PreviewKeyDown 而不是 KeyDown】
/// KeyDown 是控件**已经处理过**之后才轮到的：等到那一刻，换行符已经插进输入框了，
/// 再拦就晚了——你会看到发出去的消息前面多一个空行。
/// PreviewKeyDown 在控件之前，把它标成 Handled，这一下就当没按过。
/// </summary>
public partial class ChatPage
{
    /// <summary>已经接过一次就别再接——Handler 重建会再次触发事件，重挂会变成按一次发两条。</summary>
    private TextBox? _inputBox;

    /// <summary>
    /// 输入法是不是正在组字。
    ///
    /// 【为什么必须有这个判断】
    /// 打中文时，拼音打完、候选词还没上屏的那段过程，Enter 的意思是"就这个词"，
    /// 不是"发送"。如果这时候把消息发出去，打一半的字连同候选框一起没了，
    /// 而且发出去的是一句谁也看不懂的半成品。
    /// 这不是边角情况——这个软件的主要输入方式就是中文。
    /// </summary>
    private bool _composing;

    partial void AttachEnterToSend()
    {
        Hookup(InputEditor);

        // 页面构造的时候，原生控件往往还没建出来（Handler 是延迟创建的），
        // 建好之后会发这个事件，那时再接一次。
        InputEditor.HandlerChanged += (_, _) => Hookup(InputEditor);
    }

    private void Hookup(Editor editor)
    {
        if (editor.Handler?.PlatformView is not TextBox box || ReferenceEquals(_inputBox, box))
        {
            return;
        }

        _inputBox = box;

        // 焦点由整个输入栏的圆角边框表达，去掉 WinUI TextBox 的第二层下划线。
        var clear = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        box.BorderThickness = new Microsoft.UI.Xaml.Thickness(0);
        box.BorderBrush = clear;
        // 让文本框按内容测量高度，由外层 Grid 居中，避免原生最小高度把首行推到上方。
        box.MinHeight = 0;
        box.VerticalContentAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center;
        box.Padding = new Microsoft.UI.Xaml.Thickness(3, 2, 3, 2);
        foreach (var state in new[] { "", "PointerOver", "Focused" })
        {
            box.Resources["TextControlBorderBrush" + state] = clear;
            box.Resources["TextControlBackground" + state] = clear;
        }

        box.TextCompositionStarted += (_, _) => _composing = true;
        box.TextCompositionEnded += (_, _) => _composing = false;

        box.PreviewKeyDown += OnPreviewKeyDown;

        // 直接 Ctrl+V 贴截图 / 图片：默认会被当文本贴进来（实测贴进来的是 PNG 二进制，
        // AI 只看到乱码）。这里拦下来，改成"把图附到这条消息上"（2026-12-14）。
        box.Paste += OnPaste;
    }

    /// <summary>
    /// Ctrl+V 贴进来的是位图（截图 / 复制的图片）→ 不让它变成一串乱码文本，改成挂到待发图片上；
    /// 纯文字粘贴照常走原生粘贴（返回不处理）。复制的是图片**文件**时走「+ → 粘贴图片」。
    /// </summary>
    private void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                return;
            }

            e.Handled = true;
            _viewModel.PasteClipboardImageCommand.Execute(null);
        }
        catch
        {
            // 读剪贴板失败就让原生粘贴照常进行——至少不会丢内容。
        }
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        // 输入法正在组字：这一下 Enter 归它，不是发给 AI 的。
        if (_composing)
        {
            return;
        }

        // 按住 Shift 就是"我要换行"——照原样交给输入框，什么都不做。
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        if (shift.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        e.Handled = true;

        // 空的就不发（ViewModel 里也会挡一次，这里挡是为了不白跑一趟）。
        // 但附了图片时，没打字也能发（默认让它看图拆任务）。
        if (string.IsNullOrWhiteSpace(_viewModel.InputText) && !_viewModel.HasPendingImage)
        {
            return;
        }

        _viewModel.SendCommand.Execute(null);
    }
}
