using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Common;
using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Proactive;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

public sealed record WeekDay(DateOnly Date, string Label, bool Selected, bool Today, bool HasItems);
public sealed record UpcomingDay(string Heading, IReadOnlyList<ItemViewModel> Rows);

public partial class MainViewModel
{
    [ObservableProperty]
    public partial IReadOnlyList<WeekDay> Week { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<UpcomingDay> Upcoming { get; set; } = [];

    public string MonthLabel => $"{SelectedDay:yyyy 年 M 月}";
    public IEnumerable<ItemViewModel> PendingRows => TodayItems.Where(x => !x.IsRoutine)
        .OrderByDescending(x => x.IsInProgress).ThenBy(x => x.DayOrder);
    public IEnumerable<ItemViewModel> FinishedRows => DoneItems.Where(x => !x.IsRoutine);
    public IEnumerable<ItemViewModel> Routines => TodayItems.Concat(DoneItems).Where(x => x.IsRoutine)
        .OrderBy(x => x.DayOrder).ThenBy(x => x.Title);
    public string RoutineCount => $"{DoneItems.Count(x => x.IsRoutine)} / {Routines.Count()}";
    public bool HasFinished => FinishedRows.Any();
    public bool HasPending => PendingRows.Any();

    public string FinishedTitle => $"已完成 {FinishedRows.Count()} / {FinishedRows.Count() + PendingRows.Count()}";
    public bool NoUpcoming => Upcoming.Count == 0;
    public bool NoRoutines => !Routines.Any();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAdvice))]
    public partial string? Advice { get; set; }
    public bool ShowAdvice => !string.IsNullOrWhiteSpace(Advice);
    private readonly HashSet<(DateOnly, string)> _ignored = [];

    [RelayCommand]
    private void IgnoreAdvice()
    {
        if (Advice is not null) _ignored.Add((SelectedDay, Advice));
        Advice = null;
    }

    private async Task CheckDayAsync(DateOnly day)
    {
        var text = FindConflict();
        if (text is null && PendingRows.Any() &&
            MauiProgram.Services?.GetService<RuleRepository>() is { } rules)
        {
            var active = await rules.GetActiveAsync();
            var rule = RuleFilter.BlockingRuleFor(active, day);
            if (rule != null) text = $"你设过「{rule.Summary}」，这天还有待办。";
        }
        Advice = text != null && !_ignored.Contains((day, text)) ? text : null;
    }

    private string? FindConflict()
    {
        var timed = TodayItems.Select(row => row.Item)
            .Where(item => item.StartAt.HasValue && item.Shape == ItemShape.Timed)
            .OrderBy(item => item.StartAt).ToList();
        for (var i = 1; i < timed.Count; i++)
        {
            var first = timed[i - 1];
            var next = timed[i];
            if (first.StartAt == next.StartAt || first.EndAt > next.StartAt)
                return $"「{first.Title}」和「{next.Title}」时间重叠。";
        }
        return null;
    }

    // 与计时和完成操作共享原有行实例。
    private async Task RefreshWeekAsync()
    {
        OnPropertyChanged(nameof(MonthLabel));
        OnPropertyChanged(nameof(PendingRows));
        OnPropertyChanged(nameof(FinishedRows));
        OnPropertyChanged(nameof(Routines));
        OnPropertyChanged(nameof(RoutineCount));
        OnPropertyChanged(nameof(HasFinished));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(NoRoutines));
        OnPropertyChanged(nameof(FinishedTitle));
        OnPropertyChanged(nameof(DoneSectionTitle));

        var day = SelectedDay;
        await CheckDayAsync(day);
        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        var start = _clock.StartHour;
        var items = _calendarItems == null ? new List<Core.Entities.Item>()
            : await _calendarItems.GetMonthItemsAsync(monday, day.AddDays(31), start);
        // 截止事项保留原清单的完整范围。已跳过的事项遵循今天的跳过状态。
        if (day == _clock.Today)
        {
            items.RemoveAll(x => x.Shape == ItemShape.DeadlineOnly);
            items.AddRange(FloatingItems.Select(row => row.Item));
            items.AddRange(TodayItems.Where(row => row.Item.Shape == ItemShape.DeadlineOnly)
                .Select(row => row.Item));
        }
        var groups = items.DistinctBy(x => x.Id)
            .Where(x => x.Status != ItemStatus.Done && x.CompletionMode != CompletionMode.PerOccurrence
                && (x.StartAt ?? x.DueAt) != null && !ItemAxes.IsContainer(x))
            .GroupBy(x => DayBoundary.Resolve((x.StartAt ?? x.DueAt)!.Value.ToLocalTime(), start))
            .OrderBy(group => group.Key)
            .ToArray();

        Week = Enumerable.Range(0, 7).Select(index =>
        {
            var date = monday.AddDays(index);
            var number = date.Day == 1 ? date.ToString("M/d") : date.Day.ToString();
            return new WeekDay(date, $"周{"一二三四五六日"[index]}  {number}",
                date == day, date == _clock.Today, groups.Any(g => g.Key == date));
        }).ToArray();

        Upcoming = groups.Where(g => g.Key > day)
            .Select(g => new UpcomingDay(g.Key == _clock.Today.AddDays(1) ? "明天" : $"{g.Key:M月d日}",
                g.Select(x => FloatingItems.FirstOrDefault(row => row.Id == x.Id) ?? new ItemViewModel(x, listDay: g.Key)).OrderBy(x => x.DayOrder).ToArray()))
            .ToArray();
        OnPropertyChanged(nameof(NoUpcoming));
    }

    public async Task JumpToAsync(DateTime date)
    {
        if (date.Date == SelectedDate.Date) return;
        SelectedDate = date.Date;
        await LoadAsync();
    }

    [RelayCommand]
    private async Task PickDayAsync(WeekDay day)
    {
        SelectedDate = day.Date.ToDateTime(TimeOnly.MinValue);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task MoveWeekAsync(string direction)
    {
        SelectedDate = SelectedDate.AddDays(direction == "back" ? -7 : 7);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task NewRoutineAsync()
    {
        await Shell.Current.Navigation.PushModalAsync(
            new ItemEditPage(null, _itemRepository, () => _ = LoadAsync(), initialDay: SelectedDay, routine: true));
    }
}
