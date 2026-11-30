using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// 时间用「时:分」两个小输入框，可空——小时或分钟任一为空，整个时间就是空；
/// 没有开始时间，结束时间强制为空（空 = 不定点，只到那天）。
/// </summary>
public partial class ItemEditPage : ContentPage
{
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

        if (item.StartAt is { } s)
        {
            var t = s.ToLocalTime().TimeOfDay;
            StartHourEntry.Text = t.Hours.ToString("00");
            StartMinuteEntry.Text = t.Minutes.ToString("00");
        }

        if (item.EndAt is { } e)
        {
            var t = e.ToLocalTime().TimeOfDay;
            EndHourEntry.Text = t.Hours.ToString("00");
            EndMinuteEntry.Text = t.Minutes.ToString("00");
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

        var startTime = ParseTime(StartHourEntry.Text, StartMinuteEntry.Text);
        // 没有开始时间，结束时间强制为空。
        var endTime = startTime is null ? null : ParseTime(EndHourEntry.Text, EndMinuteEntry.Text);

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
