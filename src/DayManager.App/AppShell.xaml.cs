namespace DayManager.App;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();

        // 详情页注册成"普通页面"而不是 FlyoutItem：它不占侧边栏的位置，
        // 但压进当前页的导航栈后自带返回按钮——进得去也出得来。
        Routing.RegisterRoute("ProjectDetailPage", typeof(ProjectDetailPage));

        // 侧边栏选中态跟随当前页。
        Navigated += (_, _) => UpdateNavSelection();
        UpdateNavSelection();
    }

    // 【为什么用 CurrentItem 而不是 GoToAsync("//...")】
    // GoToAsync 的绝对路由会重置导航栈、按 ContentTemplate **重建页面**，
    // 对话页因此每次切回来都要重新加载，消息会短暂空白一下。
    // 直接换当前 FlyoutItem 只是切换可见项，页面实例保留，数据不动。
    void OnNavChat(object? sender, TappedEventArgs e) => CurrentItem = ChatItem;

    void OnNavSchedule(object? sender, TappedEventArgs e) => CurrentItem = ScheduleItem;

    void OnNavProjects(object? sender, TappedEventArgs e) => CurrentItem = ProjectsItem;

    void OnNavTime(object? sender, TappedEventArgs e) => CurrentItem = TimeItem;

    void OnNavMe(object? sender, TappedEventArgs e) => CurrentItem = MeItem;

    void OnNavSettings(object? sender, TappedEventArgs e) => CurrentItem = SettingsItem;

    /// <summary>
    /// 用当前 FlyoutItem 的 Title 决定哪一项高亮。
    ///
    /// 【为什么不拿 Route 比】
    /// Shell 的 CurrentItem.CurrentItem 层级随"当前是 FlyoutItem 还是压栈的子页面"变化，
    /// 比 Route 要处理两三层；Title 是给人看的那个值，一直稳。
    /// 压进详情页时 CurrentItem 仍是"大任务"，所以大任务那一项保持高亮，正确。
    /// </summary>
    private void UpdateNavSelection()
    {
        var title = CurrentItem?.Title ?? string.Empty;

        SetNav(NavChat, NavChatText, title == "对话");
        SetNav(NavSchedule, NavScheduleText, title == "日程");
        SetNav(NavProjects, NavProjectsText, title == "大任务");
        SetNav(NavTime, NavTimeText, title == "时间");
        SetNav(NavMe, NavMeText, title == "我");
        SetNav(NavSettings, NavSettingsText, title == "设置");
    }

    private static void SetNav(Border border, Label label, bool active)
    {
        border.BackgroundColor = active ? Color.FromArgb("#EDF3FB") : Colors.Transparent;
        label.TextColor = active ? Color.FromArgb("#3F6FB5") : Color.FromArgb("#6E6E6E");
        label.FontAttributes = active ? FontAttributes.Bold : FontAttributes.None;
    }
}
