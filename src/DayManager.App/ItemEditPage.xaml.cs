using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：形态 / 标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// 时间用无箭头的按钮点选（含「空」）；形态决定日期时间的含义：
/// 定日=当天做、定点=当天几点、截止日=那天之前完成、每天=天天重复。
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
            StartHourButton.Text = t.Hours.ToString("00");
            StartMinuteButton.Text = t.Minutes.ToString("00");
        }

        if (item.EndAt is { } e)
        {
            var t = e.ToLocalTime().TimeOfDay;
            EndHourButton.Text = t.Hours.ToString("00");
            EndMinuteButton.Text = t.Minutes.ToString("00");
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

    private async void OnStartHourClicked(object? sender, EventArgs e)
        => await PickTimeAsync(StartHourButton, HourOptions);

    private async void OnStartMinuteClicked(object? sender, EventArgs e)
        => await PickTimeAsync(StartMinuteButton, MinuteOptions);

    private async void OnEndHourClicked(object? sender, EventArgs e)
        => await PickTimeAsync(EndHourButton, HourOptions);

    private async void OnEndMinuteClicked(object? sender, EventArgs e)
        => await PickTimeAsync(EndMinuteButton, MinuteOptions);

    private async Task PickTimeAsync(Button button, string[] options)
    {
        var choice = await DisplayActionSheetAsync("选择时间", "取消", null, options);
        if (choice is null || choice == "取消")
        {
            return;
        }

        button.Text = choice == "空" ? string.Empty : choice;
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
        var startTime = ParseTime(StartHourButton.Text, StartMinuteButton.Text);
        var endTime = startTime is null ? null : ParseTime(EndHourButton.Text, EndMinuteButton.Text);

        var shapeIndex = ShapePicker.SelectedIndex;
        if (shapeIndex == 3)
        {
            // 每天：重复 + 落在某天。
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
