using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分：「到点没动」的处理（2026-12-14）。
///
/// 【这一块在做什么】
/// 今天有开始时间的事，过了点还挂着没动 → 先问一次，给四个去处：
/// 今晚补 / 明天 / 拆小 / 放弃。**一天只问一次、一个列表统一处理**，不逐条弹窗。
///
/// 【为什么不算一个新的"开口时机"】
/// 它是定稿白名单里已有的「到点没动」：运行框架写明"独立触发（不走主动开口那条链）"。
/// 通知内容也由系统说事实（几件、哪几件），不请 AI 写——
/// 避免又出现"标题由 AI 写"带来的腔调问题（通知格式待定，这条先按"系统说事实"做）。
///
/// 【四个选项各做什么】
/// - 今晚补：把开始时间挪到今天 20:00（已过 20:00 则从现在往后 30 分钟），仍在今天；
/// - 明天：挪到明天同一时刻；
/// - 拆小：开一轮「先做 10 分钟」——它就是"拆小"的落地（先动起来，不要求做完）；
/// - 放弃：标记放弃（真的不做了，永远不再出现）。
/// 今晚补 / 明天各算"被推了一次"（DeferCount+1），那个诚实的数字只在处理列表里出现。
///
/// 【提前豁免为什么不用额外按钮】
/// 不想被问的条目，右滑跳过（今天不做）或改期（挪到别天）就行——它们天然掉出集合。
/// </summary>
public partial class MainViewModel
{
    /// <summary>处理列表里的行。</summary>
    public ObservableCollection<MissedRow> MissedRows { get; } = new();

    /// <summary>今天有没有到点没动的事。</summary>
    [ObservableProperty]
    public partial bool HasMissedStart { get; set; }

    /// <summary>提示带上的话：「有 2 件到点没动」。</summary>
    [ObservableProperty]
    public partial string MissedStartText { get; set; } = string.Empty;

    /// <summary>处理浮层开没开。</summary>
    [ObservableProperty]
    public partial bool IsMissedOpen { get; set; }

    /// <summary>
    /// 重算「到点没动」。在清单装载完调；翻到别的日子时一律清空——
    /// 只有"今天"才有到点没动。
    /// </summary>
    private void UpdateMissedStart(IReadOnlyList<Item> rawItems)
    {
        try
        {
            if (SelectedDay != _clock.Today)
            {
                ClearMissed();
                return;
            }

            var now = DateTimeOffset.Now;
            var (dayStart, _) = _clock.RangeOf(_clock.Today);

            var missed = MissedStart.Collect(rawItems, now, dayStart);

            MissedRows.Clear();
            foreach (var item in missed)
            {
                MissedRows.Add(new MissedRow(item.Id, item.Title, MissedStart.Describe(item)));
            }

            HasMissedStart = MissedRows.Count > 0;
            MissedStartText = HasMissedStart ? $"有 {MissedRows.Count} 件到点没动" : string.Empty;

            if (!HasMissedStart)
            {
                IsMissedOpen = false;
            }

            // 2026-12-19「朋友核心第一刀」：到点没动先收起——不提示、不弹浮层。
            // 判定与数据保留（MissedStart.Collect / MissedRows 仍在算），只是恒不对外露出。
            MissedRows.Clear();
            HasMissedStart = false;
            MissedStartText = string.Empty;
            IsMissedOpen = false;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("计算到点没动", ex);
        }
    }

    private void ClearMissed()
    {
        MissedRows.Clear();
        HasMissedStart = false;
        MissedStartText = string.Empty;
        IsMissedOpen = false;
    }

    /// <summary>点提示带上的「处理」。</summary>
    [RelayCommand]
    private void OpenMissed()
    {
        if (HasMissedStart)
        {
            IsMissedOpen = true;
        }
    }

    /// <summary>关掉处理浮层：什么都不改。</summary>
    [RelayCommand]
    private void CloseMissed() => IsMissedOpen = false;

    [RelayCommand]
    private Task MissedTonightAsync(MissedRow row) => HandleMissedAsync(row, MissedAction.Tonight);

    [RelayCommand]
    private Task MissedTomorrowAsync(MissedRow row) => HandleMissedAsync(row, MissedAction.Tomorrow);

    [RelayCommand]
    private Task MissedSplitAsync(MissedRow row) => HandleMissedAsync(row, MissedAction.Split);

    [RelayCommand]
    private Task MissedAbandonAsync(MissedRow row) => HandleMissedAsync(row, MissedAction.Abandon);

    private enum MissedAction
    {
        Tonight,
        Tomorrow,
        Split,
        Abandon
    }

    private async Task HandleMissedAsync(MissedRow row, MissedAction action)
    {
        if (row is null)
        {
            return;
        }

        try
        {
            var today = _clock.Today;
            var closeAfter = false;

            switch (action)
            {
                case MissedAction.Tonight:
                {
                    var at = MissedStart.TonightTime(DateTimeOffset.Now, _clock.StartHour);
                    await _itemRepository.RescheduleAsync(row.Id, today, at.TimeOfDay);
                    await _itemRepository.BumpDeferCountAsync(row.Id);
                    break;
                }

                case MissedAction.Tomorrow:
                {
                    // 保留原来的时刻（14:30 没动 → 明天 14:30）。
                    var current = (await _itemRepository.GetDayListAsync(today))
                        .FirstOrDefault(x => x.Id == row.Id);
                    var time = current?.StartAt?.ToLocalTime().TimeOfDay ?? new TimeSpan(9, 0, 0);

                    await _itemRepository.RescheduleAsync(row.Id, today.AddDays(1), time);
                    await _itemRepository.BumpDeferCountAsync(row.Id);
                    break;
                }

                case MissedAction.Split:
                {
                    // 拆小 = 先做 10 分钟：开一轮专注（状态变进行中，就不再是"没动"了）。
                    // 关掉浮层让他直接看到顶部那条 10 分钟计时。
                    if (_focus is not null)
                    {
                        await _focus.StartAsync(row.Id, row.Title);
                    }

                    closeAfter = true;
                    break;
                }

                case MissedAction.Abandon:
                {
                    await _itemRepository.SetStatusAsync(row.Id, ItemStatus.Abandoned);
                    // 【2026-12-23 接回计时】放弃 = 了结：该条若还挂着 10 分钟轮就收掉，不说到点。
                    _focus?.CancelForItem(row.Id);
                    break;
                }
            }

            await LoadAsync();

            if (closeAfter || !HasMissedStart)
            {
                IsMissedOpen = false;
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>从通知「去处理」进来：切到今天、重载清单、把处理列表打开。</summary>
    private async Task OpenMissedFromNoticeAsync()
    {
        try
        {
            if (SelectedDay != _clock.Today)
            {
                SelectedDate = _clock.Today.ToDateTime(TimeOnly.MinValue);
            }

            await LoadAsync();

            if (HasMissedStart)
            {
                IsMissedOpen = true;
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Write("从通知打开到点没动", ex);
        }
    }
}
