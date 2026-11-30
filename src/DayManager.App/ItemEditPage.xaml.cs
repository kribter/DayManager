using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：形态 / 标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// 时间用输入框样式（白底灰边）的 Label 点选：空显示灰色 "--"，选了显示时间。
/// </summary>
public partial class ItemEditPage : ContentPage
{
    private static readonly string[] HourOptions = BuildOptions(0, 23, 1);
    private static readonly string[] MinuteOptions = BuildOptions(0, 55, 5);
    private static readonly string[] ShapeOptions = { "定日", "定点", "截止日", "每天" };

    private readonly ItemRepository _items;
    private readonly Guid _itemId;
    private readonly Action _onSaved;

    public ItemEditPage(Item item, ItemRepository items, Action onSaved)
    {
        InitializeComponent();
        _items = items;
        _itemId = item.Id;
        _onSaved = onSaved;

        TitleEntry.Text = item.Title;
        NotesEditor.Text = item.Notes ?? string.Empty;
        EstimateEntry.Text = item.EstimateMinutes?.ToString() ?? string.Empty;
        ImportantSwitch.IsToggled = item.Priority == Priority.High;

        var anchor = item.StartAt?.ToLocalTime() ?? item.DueAt?.ToLocalTime() ?? DateTimeOffset.Now;
        DayPicker.Date = anchor.Date;

        ShapePicker.ItemsSource = ShapeOptions;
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
            return 3; // 每天
        }

        return item.Shape switch
        {
            ItemShape.Timed => 1,
            ItemShape.DeadlineOnly => 2,
            _ => 0, // 定日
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
        if (string.IsNullOrWhiteSpace(TitleEntry.Text))
        {
            return;
        }

        var estimate = int.TryParse(EstimateEntry.Text.Trim(), out var m) && m > 0 ? m : (int?)null;

        await _items.UpdateDetailsAsync(
            _itemId,
            TitleEntry.Text,
            NotesEditor.Text,
            estimate,
            ImportantSwitch.IsToggled ? Priority.High : Priority.Normal);

        var day = DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today);
        var startTime = ParseTime(StartHourLabel.Text, StartMinuteLabel.Text);
        var endTime = startTime is null ? null : ParseTime(EndHourLabel.Text, EndMinuteLabel.Text);

        var shapeIndex = ShapePicker.SelectedIndex;
        if (shapeIndex == 3)
        {
            await _items.SetDailyAsync(_itemId, true, "FREQ=DAILY");
            await _items.RescheduleAsync(_itemId, day, null, null, ItemShape.DayTask);
        }
        else
        {
            await _items.SetDailyAsync(_itemId, false);

            var shape = shapeIndex switch
            {
                1 => ItemShape.Timed,
                2 => ItemShape.DeadlineOnly,
                _ => ItemShape.DayTask,
            };

            await _items.RescheduleAsync(
                _itemId, day,
                shapeIndex == 1 ? startTime : null,
                shapeIndex == 1 ? endTime : null,
                shape);
        }

        _onSaved();
        await Navigation.PopModalAsync();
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
