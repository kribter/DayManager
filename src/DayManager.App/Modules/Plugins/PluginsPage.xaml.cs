using DayManager.App.UI;

namespace DayManager.App.Modules.Plugins;

/// <summary>
/// 扩展管理页（Phase 2 · P2-5）：本地扩展安装审查、启停、独立凭据设置、卸载与 L3 主题包一键切换/还原。
/// </summary>
public partial class PluginsPage : ContentPage
{
    private readonly PluginsViewModel _vm;

    public PluginsPage(PluginsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        BindingContext = vm;
        UI.ShellPageFrame.Fit(this);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _vm.LoadAsync();
    }
}
