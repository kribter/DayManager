
using DayManager.App.UI;
using DayManager.App.UI.Messages;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 目标页的后台代码：只做三件事——把 ViewModel 接上、装侧边栏宽度补偿、每次出现重读。
///
/// 【为什么每次出现都要重新加载】
/// 从编辑弹窗 / 「排到…」的日程弹窗返回、或者从对话页切回来，路标、已走过、已排到的日期都可能变了。
/// 靠「返回时刷新」的约定不如无脑重查可靠；一个人就几个目标，多查一次是毫秒级。
/// （AI 改了目标则走 ItemsChangedMessage，GoalsViewModel 自己也订阅了，不依赖 OnAppearing。）
/// </summary>
public partial class GoalsPage : ContentPage
{
    private readonly GoalsViewModel _viewModel;

    public GoalsPage(GoalsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;

        // 侧边栏占位补偿：见 UI/ShellPageFrame.cs
        UI.ShellPageFrame.Fit(this);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.LoadAsync();
    }
    private void BackToSchedule(object? sender, EventArgs e) => AppShell.OpenSchedule();
}
