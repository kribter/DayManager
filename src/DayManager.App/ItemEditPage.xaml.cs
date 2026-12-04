using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;
using DayManager.App.Services.Data;

namespace DayManager.App;

/// <summary>
/// 任务详情/新建弹窗：形态 / 标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// item 传 null = 新建（标题「新建」、按钮「创建」）；传 item = 编辑（「详情」/「保存」）。
/// 时间用输入框样式的 Label 点选（空置灰）；标题必填，空则不让创建。
/// </summary>
public partial class ItemEditPage : ContentPage
{
    private static readonly string[] HourOptions = BuildOptions(0, 23, 1);
    private static readonly string[] MinuteOptions = BuildOptions(0, 55, 5);
    // 后三个都是"重复"，区别只在 RRule（设计定稿 B5）：
    // 界面不新增形态词，只在「每天」旁边多给两个预设。
    private static readonly string[] ShapeOptions = { "一次", "截止日", "每天", "工作日", "周末" };

    private readonly IItemStore _items;
    private readonly Guid? _itemId;
    private readonly Action _onSaved;

    public ItemEditPage(Item? item, IItemStore items, Action onSaved)
    {
        InitializeComponent();
        _items = items;
        _onSaved = onSaved;

        ShapePicker.ItemsSource = ShapeOptions;

        if (item is null)
        {
            _itemId = null;
            TitleLabel.Text = "新建";
            SaveButton.Text = "创建";
            DayPicker.Date = DateTime.Today;
            ShapePicker.SelectedIndex = 0; // 一次
            return;
        }

        _itemId = item.Id;
        TitleLabel.Text = "详情";
        SaveButton.Text = "保存";

        TitleEntry.Text = item.Title;
        NotesEditor.Text = item.Notes ?? string.Empty;
        EstimateEntry.Text = item.EstimateMinutes?.ToString() ?? string.Empty;
        ImportantSwitch.IsToggled = item.Priority == Priority.High;

        var anchor = item.StartAt?.ToLocalTime() ?? item.DueAt?.ToLocalTime() ?? DateTimeOffset.Now;
        DayPicker.Date = anchor.Date;
        ShapePicker.SelectedIndex = ShapeIndex(item);

        if (item.StartAt is { } s)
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

    private static int ShapeIndex(Item item)
    {
        if (item.CompletionMode == CompletionMode.PerOccurrence)
        {
            return DayManager.Core.Planning.RepeatRule.PresetLabelOf(item.RRule) switch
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

        // 预计分钟：留空=不估；填了必须是正整数，否则报错而不是静默吞掉。
        int? estimate = null;
        var estimateText = EstimateEntry.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(estimateText))
        {
            if (!int.TryParse(estimateText, out var m) || m <= 0)
            {
                await DisplayAlertAsync("预计时间不对", "预计分钟填个正整数，或者留空", "好");
                return;
            }

            estimate = m;
        }

        var priority = ImportantSwitch.IsToggled ? Priority.High : Priority.Normal;
        var day = DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today);
        var startTime = ParseTime(StartHourLabel.Text, StartMinuteLabel.Text);
        var endTime = startTime is null ? null : ParseTime(EndHourLabel.Text, EndMinuteLabel.Text);

        var shapeIndex = ShapePicker.SelectedIndex;
        var daily = shapeIndex >= 2;
        var rrule = shapeIndex switch
        {
            3 => DayManager.Core.Planning.RepeatRule.Workdays,
            4 => DayManager.Core.Planning.RepeatRule.Weekend,
            2 => DayManager.Core.Planning.RepeatRule.Daily,
            _ => (string?)null
        };
        var shape = shapeIndex switch
        {
            1 => ItemShape.DeadlineOnly,
            _ => startTime is null ? ItemShape.DayTask : ItemShape.Timed,
        };

        try
        {
            if (_itemId is null)
            {
                var created = await _items.AddAsync(TitleEntry.Text);
                await _items.UpdateDetailsAsync(created.Id, TitleEntry.Text, NotesEditor.Text, estimate, priority);
                await _items.SaveScheduleAsync(created.Id, day, startTime, endTime, shape, daily, rrule);
            }
            else
            {
                await _items.UpdateDetailsAsync(_itemId.Value, TitleEntry.Text, NotesEditor.Text, estimate, priority);
                await _items.SaveScheduleAsync(_itemId.Value, day, startTime, endTime, shape, daily, rrule);
            }

            _onSaved();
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
}
