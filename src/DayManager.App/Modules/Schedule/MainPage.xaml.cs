
using DayManager.App.UI;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 页面的"后台代码"。
///
/// 【注意这一版相比上一版变薄了多少】
/// 上一版里这里有查数据库、拼字符串、处理点击的一堆逻辑；
/// 现在只剩下三件事：接收注入进来的 ViewModel、把它设为 BindingContext、页面出现时触发一次加载。
/// 这就是 MVVM 想要的效果：界面代码只管"界面这件事"，业务逻辑都住在 ViewModel 里。
///
/// 【为什么这样写代码更好】
/// 一个判断标准是：这个文件里有没有一句业务逻辑？
/// 理想状态是一句都没有。将来要把Windows 端换成别的界面、或者做一个"只看今天"的精简版，
/// ViewModel 可以直接拿来复用，因为它完全不依赖任何控件。
/// </summary>
public partial class MainPage : ContentPage
{
    private readonly MainViewModel _viewModel;
    private double _maxTotalX;
    private DateTimeOffset _lastAppearedRefresh;
    private DateOnly _lastAppearedDay;

    private async void OpenRowMenu(object? sender, EventArgs args)
    {
        if (sender is not Button { BindingContext: ItemViewModel row }) return;
        await _viewModel.ShowActionsCommand.ExecuteAsync(row);
    }

    private async void JumpToDay(object? sender, DateChangedEventArgs args)
    {
        if (_viewModel != null && args.NewDate is DateTime date)
            await _viewModel.JumpToAsync(date);
    }
    private void OpenSearch(object? sender, EventArgs e)
    {
        _viewModel.OpenSearchCommand.Execute(null);
        // 等搜索区域完成显示，再交给原生编辑框处理键盘焦点。
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(75), () =>
        {
            if (!_viewModel.IsSearchOpen || Shell.Current?.CurrentPage != this) return;
#if WINDOWS
            if (ScheduleSearchBox.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.TextBox input)
            {
                if (input.Focus(Microsoft.UI.Xaml.FocusState.Keyboard)) return;
            }
#endif
            ScheduleSearchBox.Focus();
        });
    }

    private void GoGoals(object? sender, EventArgs e) => AppShell.GoGoals();

    public MainPage(MainViewModel viewModel)
    {
        InitializeComponent();

        // BindingContext 是数据绑定的"源头"。
        // 设置了它之后，XAML 里所有 {Binding xxx} 都会到这个对象上找属性。
        _viewModel = viewModel;
        BindingContext = _viewModel;

        // 侧边栏占位补偿：见 UI/ShellPageFrame.cs
        UI.ShellPageFrame.Fit(this);
    }

    /// <summary>
    /// 页面每次显示时调用（包括第一次打开，以及将来从其他页面返回时）。
    ///
    /// 【为什么在这里加载数据，而不是在构造函数里】
    /// 构造函数执行时界面还没显示，此时做异步操作容易引发时序问题；
    /// 更重要的是：你在手机端改了日程后返回这个页面，需要看到最新的数据，
    /// 放在 OnAppearing 里就能保证每次出现都刷新。
    ///
    /// 【为什么是 async void】
    /// 重写父类方法必须保持签名一致，而 void 方法没法 await。
    /// 这是 async void 少数几个正当使用场景之一（另一个是事件处理器）。
    /// 代价是异常不会被自动捕获，所以 LoadAsync 内部必须自己 try-catch，它确实也那么做了。
    /// </summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var now = DateTimeOffset.UtcNow;
        var today = _viewModel.LogicalToday;
        // 日程变动已通过仓储操作和 ItemsChangedMessage 刷新。
        // 短时间往返继续显示当前快照，避免清空并重建整份清单。
        if (today == _lastAppearedDay && now - _lastAppearedRefresh < TimeSpan.FromSeconds(30)) return;
        _lastAppearedDay = today;
        _lastAppearedRefresh = now;
        await _viewModel.LoadCommand.ExecuteAsync(null);

        // 2026-12-19「朋友核心第一刀」：未排 / 超载 / 容量先收起。
        // 页面出现时只加载清单，不再触发容量读取与首次容量提问
        // （原「一天大概有几小时能做事？」的弹窗入口已随容量卡一起收起）。
    }

    /// <summary>
    /// 卡片左右拖动：跟手 + 松手判断方向。
    /// 左滑（拖向负 X）＝完成，右滑（拖向正 X）＝跳过到明天。
    /// 不用 SwipeView：它在 Windows 上对鼠标拖动不响应，PanGesture 鼠标和手指都认。
    /// </summary>
    private void OnCardPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        if (sender is not Border card)
        {
            return;
        }

        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _maxTotalX = 0;
                break;

            case GestureStatus.Running:
                // 跟手：卡片跟着走，乘个系数有阻尼感；同时按方向"变色 + 提示字"。
                _maxTotalX = e.TotalX;
                card.TranslationX = e.TotalX * 0.6;

                if (e.TotalX < -5)
                {
                    card.BackgroundColor = Color.FromArgb("#B7E0C2"); // 左拖：完成（绿）
                }
                else if (e.TotalX > 5)
                {
                    // 右拖对「今天跳过的事」那一行是**撤销跳过**（再滑一次就回来），
                    // 用另一种颜色，免得看起来和"跳过"是同一个动作。
                    card.BackgroundColor = card.BindingContext is ItemViewModel { IsSkippedToday: true }
                        ? Color.FromArgb("#BBD3F0") // 淡蓝：撤销跳过
                        : Color.FromArgb("#F5CF8E"); // 橙：跳过（推到明天）
                }
                else
                {
                    card.ClearValue(Border.BackgroundColorProperty);
                }
                break;

            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                // 用 Running 阶段记录的最大位移判断，不依赖 Completed 时的 TotalX。
                var totalX = _maxTotalX;
                _maxTotalX = 0;
                card.TranslationX = 0;
                card.ClearValue(Border.BackgroundColorProperty);

                var threshold = card.Width > 0 ? card.Width / 2 : 100;
                if (totalX <= -threshold)
                {
                    _viewModel.ToggleCompleteCommand.Execute(card.BindingContext);
                }
                else if (totalX >= threshold)
                {
                    // 【再右滑一次 = 撤销跳过（2026-12-05）】
                    // 跳过段里的条目不允许任何开始方式，撤销是它唯一的出口；
                    // 单独给它一个「更多」菜单按钮太重，滑回去天然对称：
                    // 滑过去是"今天不做了"，再滑回来是"那还是做吧"。
                    if (card.BindingContext is ItemViewModel { IsSkippedToday: true } skipped)
                    {
                        _viewModel.UnskipCommand.Execute(skipped);
                    }
                    else
                    {
                        _viewModel.DelayToTomorrowCommand.Execute(card.BindingContext);
                    }
                }
                break;
        }
    }

    // ================= 分栏分隔条拖动（2026-12-03 B3） =================

    /// <summary>按下那一刻的左栏比例。拖动时用"累计位移"算新值，避免一帧一帧累加误差。</summary>
    private double _splitRatioAtStart;

    private void OnSplitPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _splitRatioAtStart = _viewModel.LeftColumnWidth.Value;
                break;

            case GestureStatus.Running:
                // 【为什么用"起始比例 + 位移 / 可用宽度"】
                // 直接累加每帧的位移会积累误差，而且手指不动时也会漂。
                // 用起点重算，松手前任何一帧都是同一个公式算出来的，不会越拖越偏。
                var width = SplitGrid.Width;
                if (width <= 0)
                {
                    return;
                }

                // 分隔条自己占 9 px，两栏可用宽度要把它扣掉。
                var usable = Math.Max(1, width - 9);
                _viewModel.SetSplitRatio(_splitRatioAtStart + e.TotalX / usable);
                break;

            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                _viewModel.SaveSplitRatio();
                break;
        }
    }
}
