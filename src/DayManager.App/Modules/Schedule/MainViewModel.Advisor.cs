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

            TimeOnly? workEnd = null;
            if (_policy is not null)
            {
                var rawEnd = await _policy.GetRawAsync(DayManager.Data.Modules.Settings.PolicyKeys.WorkHoursEnd);
                if (TimeOnly.TryParse(rawEnd, out var parsedEnd))
                {
                    workEnd = parsedEnd;
                }
            }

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
                var offset = DateTimeOffset.Now.Offset;
                var lateStart = new DateTimeOffset(prevDay.Year, prevDay.Month, prevDay.Day, 23, 30, 0, offset);
                var lateEnd = new DateTimeOffset(SelectedDay.Year, SelectedDay.Month, SelectedDay.Day, 4, 0, 0, offset);
                var lateStat = await _usage.GetRangeAsync(lateStart, lateEnd);
                lastNightLateMinutes = lateStat.AccountedSeconds / 60;
            }

            var capacity = _capacityMinutes > 0 ? _capacityMinutes : 480;
            var ctx = new ScheduleAdviceContext(
                Day: SelectedDay,
                DayItems: normalizedItems,
                Memories: memories,
                DailyCapacityMinutes: capacity,
                WorkEnd: workEnd,
                LastNightLateMinutes: lastNightLateMinutes);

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
