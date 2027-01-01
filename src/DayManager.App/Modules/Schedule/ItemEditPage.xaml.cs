using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;

#if WINDOWS
using WinCalendarDateChangedEventArgs = Microsoft.UI.Xaml.Controls.CalendarDatePickerDateChangedEventArgs;
using WinCalendarDatePicker = Microsoft.UI.Xaml.Controls.CalendarDatePicker;
#endif

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 任务详情/新建弹窗：形态 / 标题 / 日期时间 / 备注 / 预计时长（分钟） / 重要星标。
/// item 传 null = 新建（标题「新建」、按钮「创建」）；传 item = 编辑（「详情」/「保存」）。
/// 时间用输入框样式的 Label 点选（空置灰）；标题必填，空则不让创建。
/// </summary>
public partial class ItemEditPage : ContentPage
{
    private static readonly string[] HourOptions = BuildOptions(0, 23, 1);
    private static readonly string[] MinuteOptions = BuildOptions(0, 55, 5);
    // 选项用清单里的形态词（一次 / 期限 / 每天）；后三个都是"重复"，区别只在 RRule（设计定稿 B5）：
    // 界面不新增形态词，只在「每天」旁边多给两个预设。
    private static readonly string[] ShapeOptions = { "一次", "期限", "每天", "工作日", "周末" };

    private readonly IItemStore _items;
    private readonly Guid? _itemId;
    private readonly Action _onSaved;
    private readonly Guid? _projectId;
    private readonly Action<Guid>? _onSavedWithId;

    /// <param name="projectId">新建时挂到哪个目标下（「排到…」把下一段排成日程用）；编辑时忽略。</param>
    /// <param name="prefillTitle">新建时的预填标题（「排到…」带出下一段标题）。</param>
    /// <param name="prefillEstimate">新建时的预填预计分钟。</param>
    /// <param name="onSavedWithId">保存成功后带回这条记录的 Id（目标页要把它挂成「下一段的日程」）。</param>
    /// <param name="prefillNotes">新建时的预填备注（「排到…」把下一段的说明带进日程，N-3）。</param>
    public ItemEditPage(Item? item, IItemStore items, Action onSaved,
        Guid? projectId = null, string? prefillTitle = null, int? prefillEstimate = null,
        Action<Guid>? onSavedWithId = null, string? prefillNotes = null,
        DateOnly? initialDay = null, bool routine = false)
    {
        InitializeComponent();
        _items = items;
        _onSaved = onSaved;
        _projectId = projectId;
        _onSavedWithId = onSavedWithId;

        PeriodPicker.ItemsSource = DayPeriod.Choices;
        PeriodPicker.SelectedIndex = 0;
        ShapePicker.ItemsSource = ShapeOptions;

#if WINDOWS
        // Windows 上让日期显示成「1月4日」（原因见 HookWindowsDateFormat）。
        DayPicker.HandlerChanged += (_, _) => HookWindowsDateFormat();
        DayPicker.Loaded += (_, _) => HookWindowsDateFormat();
        DayPicker.DateSelected += (_, _) =>
        {
            Microsoft.Maui.Controls.Application.Current?.Dispatcher.Dispatch(HookWindowsDateFormat);
        };
#else
        // 其它平台（Android）：.NET 格式串原生生效，日期统一显示成「1月4日」。
        DayPicker.Format = "M月d日";
#endif

        if (item is null)
        {
            _itemId = null;
            TitleLabel.Text = "新建";
            SaveButton.Text = "创建";
            DayPicker.Date = initialDay?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today;
            ShapePicker.SelectedIndex = routine ? 2 : 0;
            if (!string.IsNullOrWhiteSpace(prefillTitle))
            {
                TitleEntry.Text = prefillTitle;
            }
            if (prefillEstimate is > 0)
            {
                EstimateEntry.Text = prefillEstimate.Value.ToString();
            }
            if (!string.IsNullOrWhiteSpace(prefillNotes))
            {
                NotesEditor.Text = prefillNotes;
            }
            return;
        }

        _itemId = item.Id;
        TitleLabel.Text = "详情";
        SaveButton.Text = "保存";

        TitleEntry.Text = item.Title;
        NotesEditor.Text = DayPeriod.WithoutPeriod(item.Notes);
        PeriodPicker.SelectedIndex = item.StartAt != null ? DayPeriod.Choices.Length - 1
            : Math.Max(0, Array.IndexOf(DayPeriod.Choices, DayPeriod.Read(item.Notes)));
        EstimateEntry.Text = item.EstimateMinutes?.ToString() ?? string.Empty;
        ImportantSwitch.IsToggled = item.Priority == Priority.High;

        var anchor = item.StartAt?.ToLocalTime() ?? item.DueAt?.ToLocalTime() ?? DateTimeOffset.Now;
        DayPicker.Date = anchor.Date;
        ShapePicker.SelectedIndex = ShapeIndex(item);

        if (item.Shape == ItemShape.DeadlineOnly && item.DueAt?.ToLocalTime() is { } due
            && (due.Hour != 23 || due.Minute != 59))
        {
            SetTime(StartHourBox, StartHourLabel, due.Hour);
            SetTime(StartMinuteBox, StartMinuteLabel, due.Minute);
        }
        else if (item.StartAt is { } s)
        {
            var t = s.ToLocalTime().TimeOfDay;
            SetTime(StartHourBox, StartHourLabel, t.Hours);
            SetTime(StartMinuteBox, StartMinuteLabel, t.Minutes);
        }

        if (item.EndAt is { } e)
        {
            var t = e.ToLocalTime().TimeOfDay;
            SetTime(EndHourBox, EndHourLabel, t.Hours);
            SetTime(EndMinuteBox, EndMinuteLabel, t.Minutes);
        }
    }

    private void UpdateTimeFields(object? sender, EventArgs args)
    {
        PeriodPicker.IsVisible = ShapePicker.SelectedIndex != 1;
        EndFields.IsVisible = PeriodPicker.IsVisible;
        ClockFields.IsVisible = !PeriodPicker.IsVisible || PeriodPicker.SelectedIndex == DayPeriod.Choices.Length - 1;
    }

    private static int ShapeIndex(Item item)
    {
        if (item.CompletionMode == CompletionMode.PerOccurrence)
        {
            return DayManager.Core.Modules.Schedule.RepeatRule.PresetLabelOf(item.RRule) switch
            {
                "工作日" => 3,
                "周末" => 4,
                _ => 2 // 每天
            };
        }

        return item.Shape switch
        {
            ItemShape.DeadlineOnly => 1,
            _ => 0, // 一次
        };
    }

    private async void OnStartHourTapped(object? sender, TappedEventArgs e)
        => await PickTimeAsync(StartHourBox, StartHourLabel, HourOptions);

    private async void OnStartMinuteTapped(object? sender, TappedEventArgs e)
        => await PickTimeAsync(StartMinuteBox, StartMinuteLabel, MinuteOptions);

    private async void OnEndHourTapped(object? sender, TappedEventArgs e)
        => await PickTimeAsync(EndHourBox, EndHourLabel, HourOptions);

    private async void OnEndMinuteTapped(object? sender, TappedEventArgs e)
        => await PickTimeAsync(EndMinuteBox, EndMinuteLabel, MinuteOptions);

    private async Task PickTimeAsync(Border box, Label label, string[] options)
    {
        var choice = await DisplayActionSheetAsync("选择时间", "取消", null, options);
        if (choice is null || choice == "取消")
        {
            return;
        }

        if (choice == "空")
        {
            label.Text = "--";
            label.TextColor = Colors.Gray;
            box.BackgroundColor = Color.FromArgb("#F0F0F0");
        }
        else
        {
            label.Text = choice;
            label.TextColor = Colors.Black;
            box.BackgroundColor = Colors.White;
        }
    }

    private async void OnSave(object? sender, EventArgs e)
    {
        // 必填校验：标题不能空。
        if (string.IsNullOrWhiteSpace(TitleEntry.Text))
        {
            await DisplayAlertAsync("标题不能为空", "先给这件事起个名字", "好");
            return;
        }

        // 预计时长（分钟，输入框后面有固定后缀）：留空=不估；填了必须是正整数，否则报错而不是静默吞掉。
        int? estimate = null;
        var estimateText = EstimateEntry.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(estimateText))
        {
            if (!int.TryParse(estimateText, out var m) || m <= 0)
            {
                await DisplayAlertAsync("预计时间不对", "预计时长填个正整数，或者留空", "好");
                return;
            }

            estimate = m;
        }

        var priority = ImportantSwitch.IsToggled ? Priority.High : Priority.Normal;
        var day = DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today);
        var notes = DayPeriod.Write(NotesEditor.Text, PeriodPicker.IsVisible ? PeriodPicker.SelectedIndex : 0);
        var startTime = ClockFields.IsVisible ? ParseTime(StartHourLabel.Text, StartMinuteLabel.Text) : null;
        if (PeriodPicker.IsVisible && ClockFields.IsVisible && startTime == null)
        {
            await DisplayAlertAsync("选择开始时间", "只想记个大概的话，也可以选上午、下午或晚上。", "好");
            return;
        }
        var endTime = startTime is null ? null : ParseTime(EndHourLabel.Text, EndMinuteLabel.Text);

        if (ShapePicker.SelectedIndex == 1)
        {
            // 期限只设置截止时刻。仓储用 endTime 写入 DueAt。
            endTime = startTime;
            startTime = null;
        }
        else if (endTime <= startTime)
        {
            await DisplayAlertAsync("检查时间", "结束时间应晚于开始时间。", "好");
            return;
        }

        var shapeIndex = ShapePicker.SelectedIndex;
        var daily = shapeIndex >= 2;
        var rrule = shapeIndex switch
        {
            3 => DayManager.Core.Modules.Schedule.RepeatRule.Workdays,
            4 => DayManager.Core.Modules.Schedule.RepeatRule.Weekend,
            2 => DayManager.Core.Modules.Schedule.RepeatRule.Daily,
            _ => (string?)null
        };
        var shape = shapeIndex switch
        {
            1 => ItemShape.DeadlineOnly,
            _ => startTime is null ? ItemShape.DayTask : ItemShape.Timed,
        };

        SaveButton.IsEnabled = false;
        try
        {
            if (shape == ItemShape.Timed && startTime is { } at)
            {
                var other = (await _items.GetDayListAsync(day)).FirstOrDefault(row =>
                    row.Id != _itemId && row.Status != ItemStatus.Done && row.Shape == ItemShape.Timed &&
                    row.StartAt?.ToLocalTime() is { } from && from.Date == day.ToDateTime(TimeOnly.MinValue) &&
                    (from.TimeOfDay == at ||
                     (from.TimeOfDay < at && row.EndAt?.ToLocalTime().TimeOfDay > at) ||
                     (at < from.TimeOfDay && endTime > from.TimeOfDay)));
                if (other != null && !await DisplayAlertAsync("时间有重叠",
                    $"这段时间还有「{other.Title}」，两项都保留吗？", "都保留", "换个时间")) return;
            }

            if (_itemId is null)
            {
                var created = await _items.AddAsync(TitleEntry.Text, projectId: _projectId);
                await _items.UpdateDetailsAsync(created.Id, TitleEntry.Text, notes, estimate, priority);
                await _items.SaveScheduleAsync(created.Id, day, startTime, endTime, shape, daily, rrule);
                _onSavedWithId?.Invoke(created.Id);
            }
            else
            {
                await _items.UpdateDetailsAsync(_itemId.Value, TitleEntry.Text, notes, estimate, priority);
                await _items.SaveScheduleAsync(_itemId.Value, day, startTime, endTime, shape, daily, rrule);
                _onSavedWithId?.Invoke(_itemId.Value);
            }

            _onSaved();
            await Navigation.PopModalAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("保存失败", ex.Message, "好");
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private async void OnCancel(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }

    private static void SetTime(Border box, Label label, int value)
    {
        label.Text = value.ToString("00");
        label.TextColor = Colors.Black;
        box.BackgroundColor = Colors.White;
    }

    private static string[] BuildOptions(int min, int max, int step)
    {
        var list = new List<string> { "空" };
        for (var v = min; v <= max; v += step)
        {
            list.Add(v.ToString("00"));
        }

        return list.ToArray();
    }

    private static TimeSpan? ParseTime(string? hour, string? minute)
    {
        if (!int.TryParse(hour, out var h) || !int.TryParse(minute, out var m))
        {
            return null;
        }

        if (h is < 0 or > 23 || m is < 0 or > 59)
        {
            return null;
        }

        return new TimeSpan(h, m, 0);
    }

#if WINDOWS
    /// <summary>
    /// Windows 上日期显示成「1月4日」用的平台模板（WinUI CalendarDatePicker 的写法）。
    ///
    /// 【为什么 Windows 要自己设一遍模板】
    /// MAUI 在 Windows 上会把 .NET 格式串转成 WinUI 模板，但它只认 d / M / y 和
    /// `-` `.` `/` 空格分隔的写法：`M月d日` 整段被当成"含 d 的一段"，结果只剩日期
    /// （显示成「4」），月份和「月 / 日」都会丢。所以 Android 那边用 .NET 格式串
    /// `M月d日`；Windows 这边在处理器接上后直接把平台模板写成
    /// `{month.integer}月{day.integer}日`，与别处的「1月4日」对齐。
    /// </summary>
    private const string WindowsDateFormat = "{month.integer}月{day.integer}日";

    /// <summary>把 Windows 平台控件的日期模板写回「1月4日」，并挂上用户选完日期后的重写。</summary>
    private void HookWindowsDateFormat()
    {
        if (DayPicker.Handler?.PlatformView is not WinCalendarDatePicker picker)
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
