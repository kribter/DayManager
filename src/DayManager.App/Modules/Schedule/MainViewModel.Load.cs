using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Settings;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分（「今天的量」：占时段 / 超载）。
///
/// 【为什么这是拖延的根因】定稿：只有日期没有时段的日程不占今天的位置，所以永远可以推。
/// 所以这里不显示"还剩多少时间"，只做两件事：
///   ① 提醒"还有几件没排时段"（点了直接去排）；
///   ② 明显超载时说一句，并给三个处理选项。
/// </summary>
public partial class MainViewModel
{
    private readonly PolicyRepository? _policy;

    private int _capacityMinutes;

    /// <summary>今天还有几件没排时段。</summary>
    [ObservableProperty]
    public partial int UnplacedCount { get; set; }

    /// <summary>「还有 N 件没排时段」。</summary>
    [ObservableProperty]
    public partial string UnplacedText { get; set; } = string.Empty;

    /// <summary>要有"没排时段"的提示条。</summary>
    [ObservableProperty]
    public partial bool HasUnplaced { get; set; }

    /// <summary>今天排下来的量明显超出平时。</summary>
    [ObservableProperty]
    public partial bool IsOverloaded { get; set; }

    /// <summary>「今天已经排了 5 小时，比平时多」——不给精确余额。</summary>
    [ObservableProperty]
    public partial string OverloadText { get; set; } = string.Empty;

    /// <summary>
    /// 页面出现时调：读一次"一天大概几小时"，没问过就问一次，然后重算。
    ///
    /// 【2026-12-19「朋友核心第一刀」】未排 / 超载 / 容量先收起：
    /// 这里改成 no-op——不再读容量，更不再弹「一天大概有几小时能做事？」。
    /// 原实现（读 BalanceDailyMinutes → AskCapacityOnceAsync → UpdateDayLoad）
    /// 分别保留在 AskCapacityOnceAsync 与 UpdateDayLoad 里，以后接回时恢复本方法即可。
    /// </summary>
    public Task EnsureDayLoadAsync() => Task.CompletedTask;

    /// <summary>重算今天的量。清单变化后调用。</summary>
    private void UpdateDayLoad()
    {
        try
        {
            if (!IsViewingToday)
            {
                HasUnplaced = false;
                IsOverloaded = false;
                UnplacedText = string.Empty;
                OverloadText = string.Empty;
                return;
            }

            var items = TodayItems.Concat(DoneItems).Select(x => x.Item).ToList();
            var load = DayLoadCalculator.Compute(items, _capacityMinutes);

            UnplacedCount = load.UnplacedCount;
            HasUnplaced = load.HasUnplaced;
            UnplacedText = load.UnplacedText;
            IsOverloaded = load.IsOverloaded;
            OverloadText = load.OverloadText;

            // 2026-12-19：未排 / 超载提示先收起——算出来也恒不显示（值仍算着，方便以后接回）。
            UnplacedCount = 0;
            HasUnplaced = false;
            UnplacedText = string.Empty;
            IsOverloaded = false;
            OverloadText = string.Empty;
        }
        catch (Exception ex)
        {
            CrashLogger.Write("计算今天的量", ex);
        }
    }

    /// <summary>
    /// 第一次用的时候问一句"一天大概几小时能做事"。
    ///
    /// 【为什么问一次就够】之后再校准靠数据（已排 + 使用记录 + 完成情况）。
    /// 而这个数的用途只有"判断放不放得下"，不需要精确，6 小时和 5 小时不影响任何决定。
    /// </summary>
    public async Task AskCapacityOnceAsync()
    {
        if (_capacityMinutes > 0 || _policy is null)
        {
            return;
        }

        var page = Application.Current is { Windows.Count: > 0 } app ? app.Windows[0].Page : null;
        if (page is null)
        {
            return;
        }

        var raw = await page.DisplayPromptAsync(
            "一天大概有几小时能做事？",
            "只用来判断今天排不排得下，不会显示成倒计时。填个大概数（小时）。",
            accept: "好",
            cancel: "先不填",
            keyboard: Keyboard.Numeric,
            maxLength: 2);

        if (!int.TryParse(raw?.Trim(), out var hours) || hours <= 0 || hours > 24)
        {
            return;
        }

        _capacityMinutes = hours * 60;

        try
        {
            await _policy.SetAsync(
                PolicyKeys.BalanceDailyMinutes,
                _capacityMinutes.ToString(),
                PolicySource.User);

            // 首次回答也算"手动值"：记成锚点 + 默认两周的期限。
            // 不记的话，下周一自动校准就会立刻拿两三天数据把它改掉——而那时样本还很少。
            await _policy.SetAsync(
                PolicyKeys.CapacityManualMinutes,
                _capacityMinutes.ToString(),
                PolicySource.User,
                "首次回答「一天大概有几小时能做事」");

            await _policy.SetAsync(
                PolicyKeys.CapacityManualUntil,
                _clock.Today.AddDays(14).ToString("yyyy-MM-dd"),
                PolicySource.User,
                "首次回答默认按两周锚定");
        }
        catch (Exception ex)
        {
            CrashLogger.Write("保存可用时长", ex);
        }

        UpdateDayLoad();
    }

    /// <summary>「现在排」：打开第一件没排时段的条目，让他补个钟点。</summary>
    [RelayCommand]
    private async Task PlaceUnplacedAsync()
    {
        var first = TodayItems.FirstOrDefault(x => x.Item.StartAt is null
                                                   && x.Item.Shape != ItemShape.DeadlineOnly);

        if (first is null)
        {
            return;
        }

        await EditItemAsync(first);
    }

    /// <summary>
    /// 超载时给三个选择（定稿：给选择，不给反问）。
    /// 放在动作表里而不是自动改数据——排不下这件事只有他知道该动哪件。
    /// </summary>
    [RelayCommand]
    private async Task ResolveOverloadAsync()
    {
        var page = Application.Current is { Windows.Count: > 0 } app ? app.Windows[0].Page : null;
        if (page is null)
        {
            return;
        }

        var choice = await page.DisplayActionSheetAsync(
            OverloadText,
            "先这样",
            null,
            "把一件挪到明天",
            "把预计时长改小一点");

        try
        {
            // 【为什么两个选项都只是"打开那条的编辑页"】
            // 排不下这件事只有他知道该动哪一件。替他挪/替他改预计，都是在猜。
            // 所以给他两个入口（改期 / 改预计），改完回来数字自己变。
            if (choice is "把一件挪到明天" or "把预计时长改小一点")
            {
                var last = TodayItems.LastOrDefault();
                if (last is not null)
                {
                    await EditItemAsync(last);
                }
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }
}
