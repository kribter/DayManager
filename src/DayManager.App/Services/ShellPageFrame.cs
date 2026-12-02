#if WINDOWS
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml;
using MauiWindow = Microsoft.Maui.Controls.Window;
#endif

namespace DayManager.App.Services;

/// <summary>
/// 让 Shell 里的页面别比窗口还宽。
///
/// 【这个 bug 长什么样】
/// 侧边栏用的是 <c>FlyoutBehavior="Locked"</c> + 自绘 FlyoutContent。
/// 在 WinUI 上，Shell 会把**页面**按"整个窗口的宽度"去排版，
/// 却把页面摆在侧边栏右边——于是每一页的右边都多出一截（正好是侧边栏那么宽），
/// 卡片右边缘、右上角按钮全被窗口切掉。
/// 症状很容易被误读成"布局写错了"：卡片左边对齐得好好的，
/// 只是右边少了半个按钮，而且哪一页都这样。
///
/// 【为什么补偿写在页面这一层】
/// 侧边栏由 Shell 自己排版，改不了它给页面分配多少宽度；
/// 但页面自己的根布局是可以指定宽度的——
/// 把根布局压到"窗口宽度 - 侧边栏"，右边就不再溢出。
///
/// 【为什么要读原生窗口的 ActualWidth，而不是 Window.Width / ContentPage.Width】
/// 前两版分别踩过：
///   ContentPage.Width —— 窗口被拖大/最大化后还是旧值，页面停在原来尺寸；
///   Window.Width / Density —— 缩放系数算出来的宽度在 125%/150% 下会偏，
///                              而且 MAUI 的 Window.SizeChanged 也会漏触发。
/// 原生窗口的 <c>Content.ActualWidth</c> 就是**内容区当前的 DIP 宽度**，
/// 量纲和 MAUI 布局完全一致，不用除缩放、也不会落后一帧。
///
/// 【为什么要轮询】
/// 拖窗口、最大化、还原，MAUI 侧的事件实测会漏；漏一次，右边就一直空着，
/// 看起来像"根本没修"。这里每 400ms 对一次数字，代价只是几次浮点比较，
/// 但换来的是"用户怎么改窗口大小都对"。数字没变时什么都不做，不会触发重排。
/// </summary>
public static class ShellPageFrame
{
    /// <summary>
    /// Shell 实际占掉的侧边栏宽度比 <c>FlyoutWidth=168</c> 多出来的那部分（DIP）。
    ///
    /// 【为什么要多减这一截】
    /// Shell 给页面分配的宽度是"窗口宽 - 168"，但它把页面摆在侧边栏**右边**，
    /// 而侧边栏实际占 200 左右（168 加上 Shell 自己留的边距）——
    /// 于是页面右边缘永远超出窗口 32 左右，最后那点内容被切掉。
    /// 这个数是从截图里量出来的（页面左边缘 - 窗口左边缘 - 168），
    /// 改侧边栏宽度时要重新量。
    /// </summary>
    private const double PaneWidth = 208;

    private static readonly List<ContentPage> Pages = new();
    private static IDispatcherTimer? _timer;

    /// <summary>给某一页装上补偿。重复调用无副作用。</summary>
    public static void Fit(ContentPage page)
    {
        if (DeviceInfo.Platform != DevicePlatform.WinUI)
        {
            return;
        }

        if (!Pages.Contains(page))
        {
            Pages.Add(page);
        }

        page.Loaded += (_, _) =>
        {
            EnsureTimer(page.Dispatcher);
            Apply(page);
        };
    }

    private static void EnsureTimer(IDispatcher? dispatcher)
    {
        if (_timer is not null || dispatcher is null)
        {
            return;
        }

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(400);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            foreach (var page in Pages)
            {
                Apply(page);
            }
        };
        _timer.Start();
    }

    private static void Apply(ContentPage page)
    {
        if (page.Content is not View root || page.Window is null)
        {
            return;
        }

        if (page.Width <= 0)
        {
            return;
        }

        var windowWidth = ContentWidth(page.Window);
        if (windowWidth <= 0)
        {
            return;
        }

        // 页面左边缘在窗口里的位置约等于侧边栏宽度；
        // 页面右边缘 = 侧边栏 + 页宽，要让它在窗口内，就得从右边挖掉超出的那截。
        // 【为什么用 Margin 而不是 WidthRequest】
        // 试过 WidthRequest：赋了值，Shell 的页面容器照样把内容排满整宽
        // （实测 root.Width 根本没变），所以右边依旧被切。Margin 不一样，
        // 它是"从盒子里挖掉一块"，任何父容器都会尊重。
        var overflow = PaneWidth + page.Width - windowWidth;
        var marginRight = Math.Max(0, overflow);
        if (Math.Abs(root.Margin.Right - marginRight) < 0.5)
        {
            return;
        }

        root.Margin = new Microsoft.Maui.Thickness(root.Margin.Left, root.Margin.Top, marginRight, root.Margin.Bottom);
    }

    /// <summary>内容区当前的宽度（DIP）。拿不到时退回 MAUI 的换算值。</summary>
    private static double ContentWidth(MauiWindow window)
    {
#if WINDOWS
        if (window.Handler?.PlatformView is Microsoft.UI.Xaml.Window native
            && native.Content is FrameworkElement content
            && content.ActualWidth > 0)
        {
            return content.ActualWidth;
        }
#endif

        var density = DeviceDisplay.MainDisplayInfo.Density;
        if (density <= 0)
        {
            density = 1;
        }

        return window.Width / density;
    }
}
