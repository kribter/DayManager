using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// 时间用「时 : 分」两个点选下拉（时 0-23、分每 5 分钟），都带「空」；
/// 选「空」回到灰色占位；没有开始时间，结束时间强制为空。
/// </summary>
public partial class ItemEditPage : ContentPage
{
    private static readonly string[] HourOptions = BuildOptions(0, 23, 1);
    private static readonly string[] MinuteOptions = BuildOptions(0, 55, 5);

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

        StartHourPicker.ItemsSource = HourOptions;
        StartMinutePicker.ItemsSource = MinuteOptions;
        EndHourPicker.ItemsSource = HourOptions;
        EndMinutePicker.ItemsSource = MinuteOptions;

        if (item.StartAt is { } s)
        {
            var t = s.ToLocalTime().TimeOfDay;
            StartHourPicker.SelectedIndex = HourIndex(t.Hours);
            StartMinutePicker.SelectedIndex = MinuteIndex(t.Minutes);
        }

        if (item.EndAt is { } e)
        {
            var t = e.ToLocalTime().TimeOfDay;
            EndHourPicker.SelectedIndex = HourIndex(t.Hours);
            EndMinutePicker.SelectedIndex = MinuteIndex(t.Minutes);
        }
    }

    private void OnTimePickerChanged(object? sender, EventArgs e)
    {
        // 选「空」（index 0）→ 回到未选中，显示灰色 Title，表示"没有"。
        if (sender is Picker picker && picker.SelectedIndex == 0)
        {
            picker.SelectedIndex = -1;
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

        var startTime = ParseTime(StartHourPicker, StartMinutePicker);
        // 没有开始时间，结束时间强制为空。
        var endTime = startTime is null ? null : ParseTime(EndHourPicker, EndMinutePicker);

        await _items.RescheduleAsync(
            _itemId,
            DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today),
            startTime,
            endTime);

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

    private static int HourIndex(int hour) => hour + 1; // 「空」占 index 0

    private static int MinuteIndex(int minute) => minute / 5 + 1;

    private static TimeSpan? ParseTime(Picker hourPicker, Picker minutePicker)
    {
        if (hourPicker.SelectedIndex <= 0 || minutePicker.SelectedIndex <= 0)
        {
            return null;
        }

        var hour = int.Parse((string)hourPicker.SelectedItem);
        var minute = int.Parse((string)minutePicker.SelectedItem);
        return new TimeSpan(hour, minute, 0);
    }
}
