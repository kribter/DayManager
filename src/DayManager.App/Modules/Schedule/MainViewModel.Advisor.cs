using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Modules.Schedule;
using DayManager.Core.Modules.Timer;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分（WP4：5 类安静日程建议顶部 1 条 + 底部 5 秒轻 Toast 补录条）。
/// 绝不弹系统通知；点 [记错了] 联动 WP1 记录记忆否掉计数（连否 2 次转待确认）。
/// </summary>
public partial class MainViewModel
{
    private TimeOnly _resolvedWorkEnd = ScheduleAdvisor.DefaultWorkEnd;

    [ObservableProperty]
    public partial ScheduleAdvice? TopScheduleAdvice { get; set; }

    [ObservableProperty]
    public partial bool HasScheduleAdvice { get; set; }

    [ObservableProperty]
    public partial string ScheduleAdviceText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ScheduleAdviceActionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasAdviceMemoryRef { get; set; }

    public void ApplyScheduleAdvice(ScheduleAdvice? advice)
    {
        TopScheduleAdvice = advice;
        HasScheduleAdvice = advice is not null;
        ScheduleAdviceText = advice?.Text ?? string.Empty;
        ScheduleAdviceActionText = advice?.ActionLabel ?? string.Empty;
        HasAdviceMemoryRef = advice?.RelatedMemoryId is not null;
    }

    public async Task RefreshScheduleAdviceAsync(IReadOnlyList<DayManager.Core.Entities.Item> dayItems)
    {
        if (SelectedDay != _clock.Today)
        {
            ApplyScheduleAdvice(null);
            return;
        }

        try
        {
            var memories = _memories is not null
                ? await _memories.GetAllAsync()
                : new List<DayManager.Core.Entities.AiMemory>();

            var rawStart = _policy is not null
                ? await _policy.GetRawAsync(DayManager.Data.Modules.Settings.PolicyKeys.WorkHoursStart)
                : null;
            var rawEnd = _policy is not null
                ? await _policy.GetRawAsync(DayManager.Data.Modules.Settings.PolicyKeys.WorkHoursEnd)
                : null;

            List<NightActivitySample>? routineSamples = null;
            if (_usage is not null && (RestRoutineRules.IsAutoOrUnset(rawStart) || RestRoutineRules.IsAutoOrUnset(rawEnd)))
            {
                routineSamples = await _usage.GetRecentRoutineSamplesAsync(SelectedDay, 7);
            }

            var routine = RestRoutineRules.Resolve(rawStart, rawEnd, memories, routineSamples);
            _resolvedWorkEnd = routine.WorkEnd;

            var normalizedItems = dayItems.Select(item =>
            {
                if (item.TimePeriod != DayManager.Core.Enums.TimePeriod.None || string.IsNullOrWhiteSpace(item.Notes))
                {
                    return item;
                }

                var inferred = item.Notes.Contains("上午", StringComparison.Ordinal) || item.Notes.Contains("早上", StringComparison.Ordinal)
                    ? DayManager.Core.Enums.TimePeriod.Morning
                    : item.Notes.Contains("下午", StringComparison.Ordinal)
                        ? DayManager.Core.Enums.TimePeriod.Afternoon
                        : item.Notes.Contains("晚上", StringComparison.Ordinal) || item.Notes.Contains("晚间", StringComparison.Ordinal)
                            ? DayManager.Core.Enums.TimePeriod.Evening
                            : DayManager.Core.Enums.TimePeriod.None;
                if (inferred == DayManager.Core.Enums.TimePeriod.None) return item;

                return new DayManager.Core.Entities.Item
                {
                    Id = item.Id,
                    Title = item.Title,
                    Notes = item.Notes,
                    Status = item.Status,
                    StartAt = item.StartAt,
                    EndAt = item.EndAt,
                    DueAt = item.DueAt,
                    TimePeriod = inferred,
                    EstimateMinutes = item.EstimateMinutes,
                    DurationMinutes = item.DurationMinutes,
                    Priority = item.Priority,
                    DeletedAt = item.DeletedAt
                };
            }).ToList();

            var lastNightLateMinutes = 0;
            if (_usage is not null)
            {
                var prevDay = SelectedDay.AddDays(-1);
                var lateStartMins = RestRoutineRules.ToRoutineMinutes(routine.WorkEnd) + ScheduleAdvisor.TooLateGraceMinutes;
                var lateStartLocal = prevDay.ToDateTime(TimeOnly.MinValue).AddMinutes(lateStartMins);
                var lateEndLocal = SelectedDay.ToDateTime(new TimeOnly(RestRoutineRules.RoutineDayPivotHour, 0));
                if (lateStartLocal < lateEndLocal)
                {
                    var lateStart = new DateTimeOffset(lateStartLocal, TimeZoneInfo.Local.GetUtcOffset(lateStartLocal));
                    var lateEnd = new DateTimeOffset(lateEndLocal, TimeZoneInfo.Local.GetUtcOffset(lateEndLocal));
                    var lateStat = await _usage.GetRangeAsync(lateStart, lateEnd);
                    lastNightLateMinutes = lateStat.AccountedSeconds / 60;
                }
            }

            var capacity = _capacityMinutes > 0 ? _capacityMinutes : 480;
            var ctx = new ScheduleAdviceContext(
                Day: SelectedDay,
                DayItems: normalizedItems,
                Memories: memories,
                DailyCapacityMinutes: capacity,
                WorkEnd: routine.WorkEnd,
                LastNightLateMinutes: lastNightLateMinutes,
                WorkEndMemoryId: routine.SourceMemoryId);

            ApplyScheduleAdvice(ScheduleAdvisor.PickTopSuggestion(ctx));
        }
        catch
        {
            ApplyScheduleAdvice(null);
        }
    }

    [RelayCommand]
    private void DismissScheduleAdvice()
    {
        ApplyScheduleAdvice(null);
    }

    [RelayCommand]
    private async Task RejectAdviceMemoryAsync()
    {
        var advice = TopScheduleAdvice;
        if (advice?.RelatedMemoryId is not { } memId || _memories is null)
        {
            ApplyScheduleAdvice(null);
            return;
        }

        var downgraded = await _memories.RecordRejectionAsync(memId);
        ApplyScheduleAdvice(null);
        var msg = downgraded
            ? "已记下，这条记忆已转为「待确认」，不再用来约束排程。"
            : "已记下这次不对，连否 2 次会自动请你重新确认。";
        ShowTimedToast(msg, "知道了", 5, () => Task.CompletedTask);
    }

    [RelayCommand]
    private async Task ExecuteScheduleAdviceAsync()
    {
        var advice = TopScheduleAdvice;
        if (advice is null) return;

        if (advice.TargetItemId is { } itemId)
        {
            var originalDay = SelectedDay;
            if (advice.Kind == ScheduleAdviceKind.TooLate)
            {
                var dayList = await _itemRepository.GetDayListAsync(originalDay);
                var target = dayList.FirstOrDefault(x => x.Id == itemId);
                if (target?.StartAt is { } oldStart)
                {
                    var oldTime = oldStart.LocalDateTime.TimeOfDay;
                    var duration = target.EndAt is { } oe && oe > oldStart
                        ? oe - oldStart
                        : TimeSpan.FromMinutes(Math.Max(0, target.DurationMinutes ?? target.EstimateMinutes ?? 0));

                    var newStart = _resolvedWorkEnd.Hour >= RestRoutineRules.RoutineDayPivotHour
                        ? _resolvedWorkEnd.ToTimeSpan() - duration
                        : oldTime - TimeSpan.FromHours(1);
                    if (newStart >= oldTime)
                    {
                        newStart = oldTime - TimeSpan.FromHours(1);
                    }

                    if (newStart < TimeSpan.FromHours(8))
                    {
                        newStart = TimeSpan.FromHours(8);
                    }

                    TimeSpan? newEnd = target.EndAt is not null ? newStart + duration : null;
                    TimeSpan? restoreEnd = target.EndAt?.LocalDateTime.TimeOfDay;
                    var isDaily = target.CompletionMode == DayManager.Core.Enums.CompletionMode.PerOccurrence;

                    await _itemRepository.SaveScheduleAsync(itemId, originalDay, newStart, newEnd, target.Shape, isDaily, target.RRule);
                    await LoadAsync();
                    ShowTimedToast($"已挪到 {newStart:hh\\:mm}", "撤回", 5, async () =>
                    {
                        await _itemRepository.SaveScheduleAsync(itemId, originalDay, oldTime, restoreEnd, target.Shape, isDaily, target.RRule);
                        await LoadAsync();
                    });
                    ApplyScheduleAdvice(null);
                    return;
                }
            }

            await _itemRepository.RescheduleAsync(itemId, originalDay.AddDays(1), null);
            await LoadAsync();
            ShowTimedToast("已顺延到明天", "撤回", 5, async () =>
            {
                await _itemRepository.RescheduleAsync(itemId, originalDay, null);
                await LoadAsync();
            });
        }

        ApplyScheduleAdvice(null);
    }

    // ================= 底部 5 秒轻 Toast（补录专注时长 / WP5 下一段衔接共用） =================

    private CancellationTokenSource? _toastCts;
    private RetroactiveFocusOffer? _pendingFocusOffer;
    private Func<Task>? _pendingToastAction;

    [ObservableProperty]
    public partial bool HasBottomToast { get; set; }

    [ObservableProperty]
    public partial string BottomToastText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BottomToastActionText { get; set; } = string.Empty;

    public void ShowRetroactiveFocusToast(RetroactiveFocusOffer offer)
    {
        _pendingFocusOffer = offer;
        ShowTimedToast(offer.ToastText, "记上", offer.AutoDismissSeconds, async () =>
        {
            if (_pendingFocusOffer is { } o)
            {
                await _itemRepository.AddRetroactiveMinutesAsync(o.ItemId, o.SuggestedMinutes);
                _pendingFocusOffer = null;
                await LoadAsync();
            }
        });
    }

    public void ShowTimedToast(string text, string actionText, int seconds, Func<Task> onAction)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var ct = _toastCts.Token;

        _pendingToastAction = onAction;
        BottomToastText = text;
        BottomToastActionText = actionText;
        HasBottomToast = true;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds)), ct);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        HasBottomToast = false;
                        _pendingToastAction = null;
                        _pendingFocusOffer = null;
                    }
                });
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    [RelayCommand]
    private async Task AcceptBottomToastAsync()
    {
        _toastCts?.Cancel();
        HasBottomToast = false;
        var act = _pendingToastAction;
        _pendingToastAction = null;
        if (act is not null)
        {
            await act();
        }
    }
}
