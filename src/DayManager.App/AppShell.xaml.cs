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

        // 侧边栏选中态跟随当前页。
        Navigated += (_, _) => UpdateNavSelection();
        UpdateNavSelection();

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
        border.SetAppThemeColor(BackgroundColorProperty,
            active ? Color.FromArgb("#DEE9FF") : Colors.Transparent,
            active ? Color.FromArgb("#30446B") : Colors.Transparent);
        label.SetAppThemeColor(Label.TextColorProperty,
            Color.FromArgb(active ? "#345FD3" : "#586C8C"),
            Color.FromArgb(active ? "#A6C0FF" : "#B0BED3"));
        label.FontAttributes = active ? FontAttributes.Bold : FontAttributes.None;
    }
}
