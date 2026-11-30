using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：标题 / 日期时间 / 备注 / 预计用时 / 重要星标。
/// 时间用窄的 Picker 下拉（每 15 分钟一档），结束时间可选「空」——不用 TimePicker，
/// 它在 Windows 上宽度固定很宽、也表达不了"没有"。
/// </summary>
public partial class ItemEditPage : ContentPage
{
    private static readonly string[] TimeOptions = BuildTimeOptions();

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

        // 日期取开始时间或截止日的日期，都没有就今天。
        var anchor = item.StartAt?.ToLocalTime() ?? item.DueAt?.ToLocalTime() ?? DateTimeOffset.Now;
        DayPicker.Date = anchor.Date;

        StartTimePicker.ItemsSource = TimeOptions;
        EndTimePicker.ItemsSource = TimeOptions;

        TimedSwitch.IsToggled = item.StartAt is not null;
        StartTimePicker.SelectedIndex = item.StartAt is { } s
            ? TimeToIndex(s.ToLocalTime().TimeOfDay)
            : TimeToIndex(new TimeSpan(9, 0, 0));
        EndTimePicker.SelectedIndex = item.EndAt is { } e
            ? TimeToIndex(e.ToLocalTime().TimeOfDay)
            : 0; // 0 = 空
    }

    private void OnTimedToggled(object? sender, ToggledEventArgs e)
    {
        // 时间区可见性已在 XAML 用 IsVisible 绑到 TimedSwitch。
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

        var startTime = ParseTime(StartTimePicker.SelectedItem as string);
        var endTime = ParseTime(EndTimePicker.SelectedItem as string);

        await _items.RescheduleAsync(
            _itemId,
            DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today),
            TimedSwitch.IsToggled ? startTime : null,
            TimedSwitch.IsToggled ? endTime : null);

        _onSaved();
        await Navigation.PopModalAsync();
    }

    private async void OnCancel(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }

    private static string[] BuildTimeOptions()
    {
        var list = new List<string> { "空" };
        for (var h = 0; h < 24; h++)
            for (var m = 0; m < 60; m += 15)
                list.Add($"{h:00}:{m:00}");
        return list.ToArray();
    }

    private static int TimeToIndex(TimeSpan t)
    {
        return 1 + (int)Math.Round(t.TotalMinutes / 15);
    }

    private static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == "空")
        {
            return null;
        }

        return TimeSpan.TryParse(text, out var t) ? t : null;
    }
}
