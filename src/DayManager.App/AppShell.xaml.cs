using DayManager.App.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DayManager.App;

public partial class AppShell : Shell
{
    // 【2026-12-22 复审 P2-5d】侧栏配色必须跟着主题走。
    // 以前 SetNav / 齿轮图标在 C# 里写死浅色值（选中底 #EDF3FB、字 #3F6FB5、未选中 #6E6E6E），
    // 深色主题下 XAML 的 AppThemeBinding 被覆盖掉：未选中项 #6E6E6E on #141414 对比只有 ~3.6，
    // 选中项浅蓝底也突兀。这里统一按 AppColors.IsDark 取两套值（和 XAML 的暗色未选中 #A2A2A2 对齐）：
    //   深色：选中底 #1B2A3A、选中字 #9DB8DE、未选中 #A2A2A2（对比均 ≥ 7）
    //   浅色：保持原来的 #EDF3FB / #3F6FB5 / #6E6E6E
    private static Color NavActiveBackground =>
        AppColors.IsDark ? Color.FromArgb("#1B2A3A") : Color.FromArgb("#EDF3FB");

    private static Color NavActiveText =>
        AppColors.IsDark ? Color.FromArgb("#9DB8DE") : Color.FromArgb("#3F6FB5");

    private static Color NavIdleText =>
        AppColors.IsDark ? Color.FromArgb("#A2A2A2") : Color.FromArgb("#6E6E6E");

    public AppShell()
    {
        InitializeComponent();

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

    // 【为什么用 CurrentItem 而不是 GoToAsync("//...")】
    // GoToAsync 的绝对路由会重置导航栈、按 ContentTemplate **重建页面**，
    // 对话页因此每次切回来都要重新加载，消息会短暂空白一下。
    // 直接换当前 FlyoutItem 只是切换可见项，页面实例保留，数据不动。
    void OnNavChat(object? sender, TappedEventArgs e) => CurrentItem = ChatItem;

    void OnNavSchedule(object? sender, TappedEventArgs e) => CurrentItem = ScheduleItem;

    void OnNavGoals(object? sender, TappedEventArgs e) => CurrentItem = GoalsItem;

    void OnNavMe(object? sender, TappedEventArgs e) => CurrentItem = MeItem;

    // 2026-12-23 记忆轮：插件独立入口（排在「我」后、设置齿轮上），和别的项一样只切 CurrentItem，不重建页面。
    void OnNavPlugins(object? sender, TappedEventArgs e) => CurrentItem = PluginsItem;

    void OnNavSettings(object? sender, TappedEventArgs e) => CurrentItem = SettingsItem;

    /// <summary>
    /// 从别的页切到「目标」标签（月历点目标 DDL、对话里「去目标页」之类）。
    /// 和侧栏点击一样用 CurrentItem，不重建页面。
    /// </summary>
    public static void GoGoals()
    {
        if (Shell.Current is AppShell shell)
        {
            shell.CurrentItem = shell.GoalsItem;
        }
    }

    /// <summary>
    /// 用当前 FlyoutItem 的 Title 决定哪一项高亮。
    ///
    /// 【为什么不拿 Route 比】
    /// Shell 的 CurrentItem.CurrentItem 层级随"当前是 FlyoutItem 还是压栈的子页面"变化，
    /// 比 Route 要处理两三层；Title 是给人看的那个值，一直稳。
    /// 2026-12-19 起「大任务」「时间」两项先收起（不在侧栏、FlyoutItem IsVisible=False）：
    /// 它们不再参与高亮；就算被别处切到，也只是没有任何一项高亮，不会崩。
    /// 2026-12-20 第二刀：默认 4 标签 = 日程 / 目标 / 对话 / 我；设置是底部齿轮（仍参与高亮）。
    /// 2026-12-23 记忆轮：加「插件」独立入口（我 → 插件 → 设置齿轮，同一级）；高亮走同一套 SetNav（深浅色都跟主题）。
    /// </summary>
    private void UpdateNavSelection()
    {
        var title = CurrentItem?.Title ?? string.Empty;

        SetNav(NavChat, NavChatText, title == "对话");
        SetNav(NavSchedule, NavScheduleText, title == "日程");
        SetNav(NavGoals, NavGoalsText, title == "目标");
        SetNav(NavMe, NavMeText, title == "我");
        SetNav(NavPlugins, NavPluginsText, title == "插件");
        SetNav(NavSettings, NavSettingsText, title == "设置");
        if (NavSettingsIcon is not null)
        {
            NavSettingsIcon.TextColor = title == "设置" ? NavActiveText : NavIdleText;
        }
    }

    private static void SetNav(Border border, Label label, bool active)
    {
        border.BackgroundColor = active ? NavActiveBackground : Colors.Transparent;
        label.TextColor = active ? NavActiveText : NavIdleText;
        label.FontAttributes = active ? FontAttributes.Bold : FontAttributes.None;
    }
}
