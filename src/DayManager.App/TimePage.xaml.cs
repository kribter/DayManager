using DayManager.App.ViewModels;

namespace DayManager.App;

/// <summary>
/// 时间页的后台代码（2026-12-23 轻做：今天 / 这周 两档）。
///
/// 【为什么这里只剩"进页 / 离页"两件事】
/// 页面只有文字、进度条和绑定集合，全部由 XAML 绑定驱动，不需要后台代码参与。
/// 留着的两件事：
///   - OnAppearing：每次进页默认回「今天」（不记上次选的档）+ 起定时刷新 + 立刻拉一次；
///   - OnDisappearing：停定时刷新（Shell 切走后不再每 20 秒查库）。
///
/// 【为什么 OnAppearing 要重新 StartAutoRefresh】
/// 采集是后台一直在跑的，切回来数字就该是新的。
/// OnAppearing 不保证触发，所以真正的主力是 TimeViewModel 里的定时自动刷新；
/// 页面离开时停了表，回来时必须能重新起一轮。
/// </summary>
public partial class TimePage : ContentPage
{
    private readonly TimeViewModel _viewModel;

    public TimePage(TimeViewModel viewModel)
    {
        InitializeComponent();

        BindingContext = _viewModel = viewModel;

        Services.ShellPageFrame.Fit(this);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        // 每次进页默认看「今天」：不记上次选的档。若上次停在这周，先切回再加载（不额外查库）。
        _viewModel.ReturnToToday();
        _viewModel.StartAutoRefresh();

        // 回到这一页就立刻拿一次新的（能触发的话最好，触发不了还有定时兜底）。
        await _viewModel.LoadCommand.ExecuteAsync(null);
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        _viewModel.StopAutoRefresh();

        // 离开时把档位收回「今天」：Shell 切 Tab 不保证每次都会触发 OnAppearing，
        // 这样下次回来即便没走 OnAppearing 的 ReturnToToday，看到的也还是默认的今天。
        _viewModel.ReturnToToday();
    }
}
