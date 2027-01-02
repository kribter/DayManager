using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.UI.Messages;
using Microsoft.Extensions.DependencyInjection;
using DayManager.App.Modules.Goals;
using DayManager.App.Modules.Memory;
using DayManager.App.UI;

namespace DayManager.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        CurrentItem = ScheduleItem;
        // 详情页注册成"普通页面"而不是 FlyoutItem：它不占侧边栏的位置，
        // 但压进当前页的导航栈后自带返回按钮——进得去也出得来。
        Routing.RegisterRoute("ProjectDetailPage", typeof(ProjectDetailPage));

        // 侧边栏选中态跟随当前页与 L3 主题切换；L2 独立模块随扩展状态动态挂载/摘除。
        Navigated += (_, _) => UpdateNavSelection();
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(this, (_, _) =>
            MainThread.BeginInvokeOnMainThread(RefreshSidebarTheme));
        WeakReferenceMessenger.Default.Register<PluginsChangedMessage>(this, (_, _) =>
            MainThread.BeginInvokeOnMainThread(() => _ = RefreshL2SidebarAsync()));
        UpdateNavSelection();
        _ = RefreshL2SidebarAsync();

        // 2026-12-23 记忆轮 · 每天第一次打开时整理一次昨天的对话（记忆蒸馏）。
        // 挂在 Shell 构造里：一个进程只建一次 Shell，正好对应"每天第一次打开"；
        // 服务自己扔线程池（不阻塞界面）、一天只成功记一次、失败静默，这里 fire-and-forget 即可。
        _ = MauiProgram.Services?.GetService<DailyMemoryService>()?.TryDistillOnFirstOpenAsync();
    }
    private void OnNavChat(object? sender, TappedEventArgs e) { if (CurrentItem != ChatItem) CurrentItem = ChatItem; }
    private void OnNavSchedule(object? sender, TappedEventArgs e) { if (CurrentItem != ScheduleItem) CurrentItem = ScheduleItem; }
    private void OnNavTime(object? sender, TappedEventArgs e) => CurrentItem = TimeItem;
    private void OnNavMe(object? sender, TappedEventArgs e) => CurrentItem = MeItem;
    private void OnNavPlugins(object? sender, TappedEventArgs e) => CurrentItem = PluginsItem;
    private void OnNavSettings(object? sender, TappedEventArgs e) => CurrentItem = SettingsItem;

    public static void OpenSchedule(bool month = false)
    {
        if (Current is not AppShell shell) return;
        shell.CurrentItem = shell.ScheduleItem;
        shell.Dispatcher.Dispatch(() =>
        {
            if (shell.CurrentPage?.BindingContext is not Modules.Schedule.MainViewModel vm) return;
            if (month) vm.ShowMonthViewCommand.Execute(null);
            else vm.ShowListViewCommand.Execute(null);
        });
    }

    public static void OpenTime()
    {
        if (Current is AppShell shell) shell.CurrentItem = shell.TimeItem;
    }

    public static void GoGoals()
    {
        if (Current is AppShell shell) shell.CurrentItem = shell.GoalsItem;
    }

    private async Task RefreshL2SidebarAsync()
    {
        try
        {
            var api = MauiProgram.Services?.GetService<DayManager.App.Infrastructure.ApiClient>();
            var guard = MauiProgram.Services?.GetService<DayManager.App.Infrastructure.BackendGuard>();
            if (api is null || guard is null) return;

            var health = await guard.EnsureAsync();
            if (!health.Ok) return;

            var list = await api.GetPluginsAsync(reload: false);
            if (!list.Ok) return;

            var l2Items = list.Items
                .Where(p => p.Enabled && string.Equals(p.Tier, "L2", StringComparison.OrdinalIgnoreCase) && p.Manifest is not null)
                .ToList();

            MainThread.BeginInvokeOnMainThread(() =>
            {
                L2SidebarStack.Children.Clear();
                foreach (var p in l2Items)
                {
                    var navTitle = !string.IsNullOrWhiteSpace(p.Manifest?.Ui?.NavTitle) ? p.Manifest!.Ui!.NavTitle : p.Name;
                    var icon = !string.IsNullOrWhiteSpace(p.Manifest?.Ui?.Icon) ? p.Manifest!.Ui!.Icon : "🧩";
                    var row = new Border
                    {
                        HeightRequest = 40,
                        StrokeThickness = 0,
                        StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 },
                        Padding = new Thickness(14, 0),
                        BackgroundColor = Colors.Transparent,
                        Content = new HorizontalStackLayout
                        {
                            VerticalOptions = LayoutOptions.Center,
                            Spacing = 10,
                            Children =
                            {
                                new Label { Text = icon, FontSize = 15, VerticalOptions = LayoutOptions.Center },
                                new Label { Text = navTitle, FontSize = 14, VerticalOptions = LayoutOptions.Center }
                            }
                        }
                    };
                    var tap = new TapGestureRecognizer();
                    tap.Tapped += async (_, _) =>
                    {
                        var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                        if (page is not null && p.Manifest is not null)
                        {
                            await page.Navigation.PushModalAsync(
                                new Modules.Plugins.PluginModulePage(p.Manifest, p.DirectoryPath, api, guard, isPreview: false));
                        }
                    };
                    row.GestureRecognizers.Add(tap);
                    L2SidebarStack.Children.Add(row);
                }
            });
        }
        catch
        {
            // 侧栏动态加载失败不影响主界面导航
        }
    }

    private void RefreshSidebarTheme()
    {
        if (Application.Current?.Resources.TryGetValue("ThemeSidebarBg", out var bg) == true && bg is Color c)
        {
            SidebarGrid.BackgroundColor = c;
        }

        foreach (var nav in new[] { NavChat, NavSchedule, NavTime, NavMe, NavPlugins, NavSettings })
        {
            nav.StyleId = string.Empty;
        }

        UpdateNavSelection();
    }

    private void UpdateNavSelection()
    {
        SetNav(NavChat, NavChatText, CurrentItem == ChatItem);
        SetNav(NavSchedule, NavScheduleText, CurrentItem == ScheduleItem || CurrentItem == GoalsItem);
        SetNav(NavTime, NavTimeText, CurrentItem == TimeItem);
        SetNav(NavMe, NavMeText, CurrentItem == MeItem);
        SetNav(NavPlugins, NavPluginsText, CurrentItem == PluginsItem);
        SetNav(NavSettings, NavSettingsText, CurrentItem == SettingsItem);
        Hills.Opacity = CurrentItem == ChatItem ? 0 : 1;
    }

    private static void SetNav(Border border, Label label, bool active)
    {
        if (border.StyleId == (active ? "selected" : "unselected")) return;
        border.StyleId = active ? "selected" : "unselected";

        var activeLightText = Application.Current?.Resources.TryGetValue("ThemePrimary", out var res) == true && res is Color c
            ? c
            : Color.FromArgb("#345FD3");

        border.SetAppThemeColor(BackgroundColorProperty,
            active ? Color.FromArgb("#DEE9FF") : Colors.Transparent,
            active ? Color.FromArgb("#30446B") : Colors.Transparent);
        label.SetAppThemeColor(Label.TextColorProperty,
            active ? activeLightText : Color.FromArgb("#586C8C"),
            Color.FromArgb(active ? "#A6C0FF" : "#B0BED3"));
        label.FontAttributes = active ? FontAttributes.Bold : FontAttributes.None;
    }
}
