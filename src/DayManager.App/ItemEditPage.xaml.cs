using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Repositories;

namespace DayManager.App;

/// <summary>
/// 任务详情编辑弹窗：标题 / 日期时间（开始-结束）/ 备注 / 预计用时 / 重要星标。
/// 用一个模态页 + 半透明背景 + 居中卡片，做出"弹窗"的效果（桌面居中，手机全屏 sheet）。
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

        // 日期取开始时间或截止日的日期，都没有就今天。
        var anchor = item.StartAt?.ToLocalTime() ?? item.DueAt?.ToLocalTime() ?? DateTimeOffset.Now;
        DayPicker.Date = anchor.Date;

        TimedSwitch.IsToggled = item.StartAt is not null;
        StartTimePicker.Time = item.StartAt?.ToLocalTime().TimeOfDay ?? new TimeSpan(9, 0, 0);
        HasEndSwitch.IsToggled = item.EndAt is not null;
        EndTimePicker.Time = item.EndAt?.ToLocalTime().TimeOfDay ?? new TimeSpan(10, 0, 0);
    }

    private void OnTimedToggled(object? sender, ToggledEventArgs e)
    {
        // 时间区的可见性已在 XAML 用 IsVisible 绑到 TimedSwitch，这里无需额外处理。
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

        await _items.RescheduleAsync(
            _itemId,
            DateOnly.FromDateTime(DayPicker.Date ?? DateTime.Today),
            TimedSwitch.IsToggled ? StartTimePicker.Time : null,
            TimedSwitch.IsToggled && HasEndSwitch.IsToggled ? EndTimePicker.Time : null);

        _onSaved();
        await Navigation.PopModalAsync();
    }

    private async void OnCancel(object? sender, EventArgs e)
    {
        await Navigation.PopModalAsync();
    }
}
