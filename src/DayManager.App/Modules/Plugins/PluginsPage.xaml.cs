using DayManager.App.UI;

namespace DayManager.App.Modules.Plugins;

/// <summary>
/// 插件页（2026-12-23 占位）：目前只有一页空态，没有 ViewModel、没有命令、没有按钮。
/// 页面本身由 Shell 的 FlyoutItem（PluginsItem / Route=PluginsPage）承载，标题交给 Shell 标题栏。
/// 以后真做插件列表时，再在这里接 ViewModel；此刻保持最薄。
/// </summary>
public partial class PluginsPage : ContentPage
{
    public PluginsPage()
    {
        InitializeComponent();

        // 和其他页一样：Shell 固定侧边栏会让页面按整窗宽排版，右侧被切掉。
        UI.ShellPageFrame.Fit(this);
    }
}
