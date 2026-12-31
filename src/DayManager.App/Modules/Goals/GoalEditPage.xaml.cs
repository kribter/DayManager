
#if WINDOWS
using WinCalendarDateChangedEventArgs = Microsoft.UI.Xaml.Controls.CalendarDatePickerDateChangedEventArgs;
using WinCalendarDatePicker = Microsoft.UI.Xaml.Controls.CalendarDatePicker;
#endif

using DayManager.App.Modules.Schedule;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 新建 / 编辑目标弹窗的后台代码。
///
/// 【为什么校验 / 确认 / 关闭弹窗放在这里，而不是塞进 ViewModel】
/// 「还差一点」「删除目标」这些都要弹系统对话框，并且要在弹窗自己身上 PopModalAsync；
/// 和 ItemEditPage 一样，页面负责把话问清楚、把弹窗关掉；ViewModel 只管状态和写库。
/// 这样 ViewModel 不依赖 Shell / 页面，也更容易单测（校验、截止时刻拼接都在 VM 里）。
/// </summary>
public partial class GoalEditPage : ContentPage
{
    private readonly GoalEditViewModel _viewModel;

    public GoalEditPage(GoalEditViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;

#if WINDOWS
        // Windows 上让日期显示成「12月25日」（原因见 ItemEditPage.HookWindowsDateFormat）：
        // MAUI 只认 d / M / y 与分隔符，中文格式串会被吞掉。
        DeadlinePicker.HandlerChanged += (_, _) => HookWindowsDateFormat();
        DeadlinePicker.Loaded += (_, _) => HookWindowsDateFormat();
        DeadlinePicker.DateSelected += (_, _) =>
        {
            Application.Current?.Dispatcher.Dispatch(HookWindowsDateFormat);
        };
#else
        // 其它平台（Android）：.NET 格式串原生生效，日期统一显示成「12月25日」。
        DeadlinePicker.Format = "M月d日";
#endif

        // 卡片宽 / 高跟着窗口走；路标加到 8 个时卡片内部滚动，底部按钮始终可见。
        SizeChanged += (_, _) => FitCardToWindow(Width, Height);
    }

    /// <summary>
    /// 把弹窗卡片限制在窗口内：宽最多 480，左右各留 24 的遮罩边距；高最多 780，上下各留 20 再加一点余量。
    /// 【为什么不用 XAML 写死 MaximumHeightRequest】
    /// 窗口高度不固定（截图 / 小屏 / 最大化）；写死 700 在矮窗口里照样会被切掉底部按钮。
    /// </summary>
    private void FitCardToWindow(double width, double height)
    {
        if (width > 0)
        {
            EditorCard.WidthRequest = Math.Min(480, Math.Max(300, width - 48));
        }

        if (height > 0)
        {
            EditorCard.MaximumHeightRequest = Math.Max(320, Math.Min(780, height - 64));
        }
    }

    private async void OnSave(object? sender, EventArgs e)
    {
        if (_viewModel.Validate() is { } error)
        {
            await DisplayAlertAsync("还差一点", error, "好");
            return;
        }

        try
        {
            await _viewModel.SaveAsync();

            // 保存成功：目标页的重载由 VM 的 onSaved 回调触发（先于这里关弹窗发起，闸门保证按序落地）。
            await Navigation.PopModalAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("保存失败", ex.Message, "好");
        }
    }

    private async void OnCancel(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }

    private async void OnDelete(object? sender, EventArgs e)
    {
        if (_viewModel.IsNew)
        {
            return;
        }

        // 删除不可逆：二次确认，并且把「只删目标、日程会留着」写进同一句话里。
        var ok = await DisplayAlertAsync(
            "删除这个目标",
            $"「{_viewModel.Name}」会被删掉，不能恢复。\n只删目标本身，已排的日程会留着，不会一起删。",
            "删除",
            "算了");

        if (!ok)
        {
            return;
        }

        try
        {
            await _viewModel.DeleteAsync();
            await Navigation.PopModalAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("删除失败", ex.Message, "好");
        }
    }

#if WINDOWS
    // 和 ItemEditPage 同一套 Windows 日期模板（原因与写法见那里）。
    private const string WindowsDateFormat = "{month.integer}月{day.integer}日";

    private void HookWindowsDateFormat()
    {
        if (DeadlinePicker.Handler?.PlatformView is not WinCalendarDatePicker picker)
        {
            return;
        }

        picker.DateFormat = WindowsDateFormat;

        // 用户选完日期时，MAUI 的映射会按 Format 把模板重置掉；
        // 它的订阅在处理器连接时就挂好了、比这里早，所以这里后执行，能把模板再写回来。
        picker.DateChanged -= OnWindowsDateChanged;
        picker.DateChanged += OnWindowsDateChanged;
    }

    private void OnWindowsDateChanged(WinCalendarDatePicker sender, WinCalendarDateChangedEventArgs args)
    {
        sender.DateFormat = WindowsDateFormat;
    }
#endif
}
