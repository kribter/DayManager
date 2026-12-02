namespace DayManager.App.Services;

/// <summary>
/// 让 Shell 里的页面别比窗口还宽。
///
/// 【这个 bug 长什么样】
/// 侧边栏用的是 <c>FlyoutBehavior="Locked"</c> + 自绘 FlyoutContent。
/// 在 WinUI 上，Shell 会把**页面**按"整个窗口的宽度"去排版，
/// 却把页面摆在侧边栏右边——于是每一页的右边都多出一截（正好是侧边栏那么宽），
/// 卡片右边缘、卡片右上角的按钮全被窗口切掉。
/// 症状很容易被误读成"布局写错了"：卡片左边对齐得好好的，
/// 只是右边少了半个按钮，而且哪一页都这样。
///
/// 【为什么补偿写在页面这一层】
/// 侧边栏由 Shell 自己排版，改不了它给页面分配多少宽度；
/// 但页面自己的根布局是可以指定宽度的——
/// 把根布局压到"窗口逻辑宽度 - 侧边栏"，右边就不再溢出。
///
/// 【为什么窗口宽度要除以 Density】
/// <c>Window.Width</c> 在 WinUI 上是**物理像素**，而页面里的宽度都是逻辑像素
/// （<c>ContentPage.Width</c> 就是逻辑值）。不换算的话，在 125% 缩放的屏幕上
/// 会压得过窄，100% 缩放的屏幕上又压得不够——看起来像偶发的、时好时坏。
/// </summary>
public static class ShellPageFrame
{
    /// <summary>
    /// 侧边栏占掉的逻辑宽度（FlyoutWidth 168 + Shell 自己留的边距）。
    /// 这是唯一一处硬编码，改动侧边栏宽度时这里要跟着改。
    /// </summary>
    private const double FlyoutWidth = 192;

    /// <summary>给某一页装上补偿。重复调用无副作用。</summary>
    public static void Fit(ContentPage page)
    {
        if (DeviceInfo.Platform != DevicePlatform.WinUI)
        {
            return;
        }

        page.Loaded += (_, _) => Apply(page);

        // 用户拖窗口大小时也要跟着变，否则最大化一次就得重启。
        page.SizeChanged += (_, _) => Apply(page);
    }

    private static void Apply(ContentPage page)
    {
        if (page.Content is not View root)
        {
            return;
        }

        var window = page.Window;
        if (window is null || window.Width <= 0)
        {
            return;
        }

        var density = DeviceDisplay.MainDisplayInfo.Density;
        if (density <= 0)
        {
            density = 1;
        }

        var available = window.Width / density - FlyoutWidth;
        if (available < 320)
        {
            available = 320;
        }

        // 差距太小就别动：每帧都赋一次 WidthRequest 会反过来触发重排，界面会抖。
        if (Math.Abs(root.WidthRequest - available) < 1)
        {
            return;
        }

        root.HorizontalOptions = LayoutOptions.Start;
        root.WidthRequest = available;
    }
}
