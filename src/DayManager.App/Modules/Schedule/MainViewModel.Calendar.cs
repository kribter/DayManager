using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Goals;
using DayManager.Core.Common;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分（日程页的「月历」视图，2026-12-20 第二刀 A）。
///
/// 【为什么拆成 partial 文件】
/// MainViewModel 已经九百多行；月历是独立的一块状态（视图开关、当前月份、42 格、命令）。
/// 放一起改一处要读整个文件。分部类不改任何调用点。
///
/// 【视图记忆的边界（设计稿 §2.1）】
///   - 只记「上次停在哪一种视图」（ui.scheduleView = "list" | "month"），初始今天清单；
///   - **不记翻到的日期 / 月份**：打开仍是今天 / 本月；
///   - 「今天清单」tab → 回今天 + 存 list；「月历」tab → 存 month；
///   - 点某天 → 切到那天的清单，但**不写偏好**（临时去看一眼，下次打开仍停在上次记住的视图）；
///   - 月历里的「今天」→ 回本月，保持月历，不改记住的视图。
/// </summary>
public partial class MainViewModel
{
    private const string KeyScheduleView = "ui.scheduleView";
    private const string ScheduleViewList = "list";
    private const string ScheduleViewMonth = "month";

    /// <summary>目标页在 AppShell 里的 Route（lead 在 AppShell 加的 FlyoutItem）。</summary>
    private const string GoalsRoute = "GoalsPage";

    /// <summary>目标仓库：只用于月历上的「目标 DDL」和勾完成时推进「下一段」。可空（没有目标能力时安静降级）。</summary>
    private readonly GoalRepository? _goals;

    /// <summary>
    /// 月历的整月取数用。MainViewModel 平时只认 IItemStore 这个窄接口，
    /// 但 GetMonthItemsAsync 是这次新加的月历专用查询、只在 ItemRepository 上（没往 IItemStore 里扩）。
    /// 直接注入 ItemRepository（DI 单例），和 BeforeReminderService 同一个做法；可空防御。
    /// </summary>
    private readonly ItemRepository? _calendarItems;

    /// <summary>当前是不是月历视图。默认 false = 今天清单；构造时按偏好恢复。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView))]
    public partial bool IsMonthView { get; set; }

    /// <summary>今天清单视图 = 非月历。XAML 用它控制清单相关行的显隐。</summary>
    public bool IsListView => !IsMonthView;

    /// <summary>
    /// 月历当前显示的月份（始终是当月 1 号）。翻月改它，不影响 SelectedDate（清单看的是哪一天）。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MonthTitle))]
    public partial DateOnly CalendarMonth { get; set; }

    /// <summary>顶部标题「2026年12月」。</summary>
    public string MonthTitle => MonthGrid.MonthTitle(CalendarMonth.Year, CalendarMonth.Month);

    /// <summary>42 格（6 行 × 7 列，周一开头），每格带当天最多 2 条条目与 +N。</summary>
    public ObservableCollection<CalendarDayViewModel> CalendarDays { get; } = new();

    /// <summary>
    /// 星期表头（周一 → 周日）。XAML 为了让 7 个表头与 7 列逐格对齐写死了同样 7 个字；
    /// 这份列表是口径出处，冒烟/以后改成模板时对照用。
    /// </summary>
    public IReadOnlyList<string> CalendarWeekdayHeaders { get; } = new[] { "一", "二", "三", "四", "五", "六", "日" };

    /// <summary>
    /// 构造时调用：按 Preferences 恢复上次的视图，并把「本月」定下来。
    /// 只恢复视图，不恢复日期 / 月份（设计稿 §2.1：打开仍是今天 / 本月）。
    /// </summary>
    private void InitializeCalendarView()
    {
        var today = _clock.Today;
        CalendarMonth = new DateOnly(today.Year, today.Month, 1);

        var saved = Preferences.Default.Get(KeyScheduleView, ScheduleViewList);
        IsMonthView = string.Equals(saved, ScheduleViewMonth, StringComparison.OrdinalIgnoreCase);
    }

    private static void SaveScheduleView(string view) => Preferences.Default.Set(KeyScheduleView, view);

    // ================= 视图切换 =================

    /// <summary>点「今天清单」：回今天 + 清单视图 + 记住 list。</summary>
    [RelayCommand]
    private async Task ShowListViewAsync()
    {
        IsMonthView = false;
        SaveScheduleView(ScheduleViewList);

        // 「今天清单」tab 的语义就是回今天，不只是切视图（设计稿 §2.1）。
        var today = _clock.Today;
        CalendarMonth = new DateOnly(today.Year, today.Month, 1);
        SelectedDate = today.ToDateTime(TimeOnly.MinValue);

        await LoadAsync();
    }

    /// <summary>
    /// 点「月历」：视图切到月历 + 记住 month；显示 SelectedDay 所在月（初始即本月）。
    ///
    /// 【为什么先 CloseSearch】
    /// 搜索只在清单里有。留着跨日期搜索结果，切回清单时会突然又冒出来，
    /// 像是一次没关掉的搜索在等着人。切走就收起来。
    /// </summary>
    [RelayCommand]
    private async Task ShowMonthViewAsync()
    {
        CloseSearch();

        CalendarMonth = new DateOnly(SelectedDay.Year, SelectedDay.Month, 1);
        IsMonthView = true;
        SaveScheduleView(ScheduleViewMonth);

        await LoadAsync();
    }

    // ================= 月份导航 =================

    [RelayCommand]
    private async Task PrevMonthAsync()
    {
        CalendarMonth = CalendarMonth.AddMonths(-1);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task NextMonthAsync()
    {
        CalendarMonth = CalendarMonth.AddMonths(1);
        await LoadAsync();
    }

    /// <summary>月历里的「今天」：回本月（保持月历），并把清单的选中日也拨回今天。</summary>
    [RelayCommand]
    private async Task CalendarTodayAsync()
    {
        var today = _clock.Today;
        CalendarMonth = new DateOnly(today.Year, today.Month, 1);
        SelectedDate = today.ToDateTime(TimeOnly.MinValue);

        // 保持月历（不写 view 偏好）；LoadAsync 末尾会按 IsMonthView 刷月历。
        await LoadAsync();
    }

    // ================= 点日期 / 点条目 =================

    /// <summary>
    /// 点某格的日期数字（或 +N）：切到那天的清单。
    ///
    /// 【为什么这里不 SaveScheduleView】
    /// 这是在月历里「临时去看某一天」，不是「我以后都想用清单」。
    /// 写偏好的话，用户只是点了一天看一眼，下次打开就再也回不到月历了——
    /// 设计稿专门说了「只记视图，不记翻到的日期」。
    /// </summary>
    [RelayCommand]
    private async Task OpenCalendarDayAsync(CalendarDayViewModel? day)
    {
        if (day is null)
        {
            return;
        }

        SelectedDate = day.Date.ToDateTime(TimeOnly.MinValue);
        IsMonthView = false;

        await LoadAsync();
    }

    /// <summary>
    /// 点一条月历条目：事项 → 同款编辑弹窗（ItemEditPage，onSaved 后 LoadAsync 会刷月历）；
    /// 目标 DDL → 目标页。
    /// </summary>
    [RelayCommand]
    private async Task OpenCalendarEntryAsync(CalendarEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            if (entry.IsGoalDeadline)
            {
                // 按 lead 的约定：从 Shell 的 FlyoutItem 里按 Route 找目标页，直接切 CurrentItem
                // （不重建页面、不重置导航栈）。找不到时退回 AppShell 提供的静态入口。
                var goalsItem = Shell.Current?.Items
                    .OfType<FlyoutItem>()
                    .FirstOrDefault(x => x.Route == GoalsRoute);

                if (goalsItem is not null && Shell.Current is not null)
                {
                    Shell.Current.CurrentItem = goalsItem;
                }
                else
                {
                    AppShell.GoGoals();
                }

                return;
            }

            if (entry.Item is { } item)
            {
                // 和 EditItemAsync 同款：同一个 ItemEditPage、同一个 onSaved 回调。
                // LoadAsync 在月历视图下末尾会 LoadCalendarAsync，保存后月历立刻跟着变。
                await Shell.Current.Navigation.PushModalAsync(
                    new ItemEditPage(item, _itemRepository, () => _ = LoadAsync()));
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    // ================= 月历取数 =================

    /// <summary>
    /// 读当前 CalendarMonth 的整月数据，重建 42 格。
    ///
    /// 【取数范围跟日界（2026-12-22 第一单 §5.2 / 设计稿 §10.3）】
    /// 事项：当月 1 号的日界时刻到次月 1 号的日界时刻（ItemRepository.GetMonthItemsAsync 带 _clock.StartHour）；
    /// 目标：Active 且 Deadline 按同一日界归到当月的日子。
    /// 归格也用同一个 DayBoundary.Resolve(moment, _clock.StartHour)：
    /// 有 StartAt 按 StartAt、否则按 DueAt；目标按 Deadline。
    /// 例：日界 4 点时 12-22 01:00 的定时落 12-21 格；12-01 02:00 属 11-30，不进 12 月视图。
    /// 「今天」高亮 / 初始月 / 月历里的「今天」仍用 _clock.Today（已是日界今天，别改回自然日）。
    /// 相邻月的填充格只显示日期数字，不显示条目——它们只是 6 行排满的占位；
    /// 取数只覆盖本月日界区间，所以属于上/下月末凌晨的条目不会进相邻月格，翻过去才看。
    ///
    /// 【为什么 42 格整体重建，而不是就地更新】
    /// 翻月/刷新时日子全换了，就地改容易留下上一月的残影（+N 算错、今天高亮留在旧格）。
    /// 42 个 VM 重建的代价可以忽略，换来「每次刷新都是一个确定的新月历」。
    ///
    /// 【压缩 / 日常 / +N 在哪算】
    /// 本方法只负责「按日界归堆」；每格显示哪 2 条、+N 数谁、日常几条、Done 不占格，
    /// 由 CalendarDayViewModel 构造函数转交 Core 的 CalendarAgenda.Plan（纯函数，冒烟可断言）。
    /// </summary>
    private async Task LoadCalendarAsync()
    {
        try
        {
            var firstDay = new DateOnly(CalendarMonth.Year, CalendarMonth.Month, 1);
            var lastDayExclusive = firstDay.AddMonths(1);
            var dayStartHour = _clock.StartHour;

            var items = _calendarItems is null
                ? new List<Item>()
                : await _calendarItems.GetMonthItemsAsync(firstDay, lastDayExclusive, dayStartHour);

            // 目标读失败不该让整张月历空掉：事项照常显示，DDL 这一层安静降级（日志留痕）。
            var goals = new List<Goal>();
            if (_goals is not null)
            {
                try
                {
                    goals = await _goals.GetAllAsync();
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("月历读取目标 DDL", ex);
                }
            }

            // 按日界归堆（和今天清单同一套 DayBoundary）。每条只进它自己的那一天：
            // 有 StartAt 按 StartAt、其余按 DueAt。12-22 01:00（日界 4 点）→ 落 12-21 格。
            var byDay = new Dictionary<DateOnly, List<CalendarEntryViewModel>>();

            foreach (var item in items)
            {
                if ((item.StartAt ?? item.DueAt) is not { } moment)
                {
                    // 既无开始也无截止的零散待办在月历上无日子可归：它们只属于「今天清单」，
                    // 不硬塞到今天这一格（否则每天打开月历都看到同一条）。
                    continue;
                }

                var day = DayBoundary.Resolve(moment, dayStartHour);
                AddEntry(byDay, day, CalendarEntryViewModel.FromItem(item));
            }

            foreach (var goal in goals)
            {
                // 只有进行中的目标把 DDL 放上月历：已达成 / 先放下的不占格子（设计稿 §3.1：不催、不施压）。
                if (goal.Status != ProjectStatus.Active || goal.Deadline is not { } deadline)
                {
                    continue;
                }

                // 目标 DDL 跟同一套日界：日界 4 点时 12-22 01:00 的 DDL 归 12-21 格。
                var day = DayBoundary.Resolve(deadline, dayStartHour);
                if (day < firstDay || day >= lastDayExclusive)
                {
                    continue;
                }

                AddEntry(byDay, day, CalendarEntryViewModel.FromGoal(goal.Id, goal.Name, deadline));
            }

            var today = _clock.Today;
            var days = MonthGrid.Build(firstDay.Year, firstDay.Month);
            var rebuilt = new List<CalendarDayViewModel>(MonthGrid.CellCount);

            foreach (var d in days)
            {
                var entries = byDay.TryGetValue(d.Date, out var list)
                    ? list
                    : new List<CalendarEntryViewModel>();
                // 排序 / 截断 / 日常计数都在 CalendarDayViewModel 里交给 CalendarAgenda.Plan。
                rebuilt.Add(new CalendarDayViewModel(d, today, entries));
            }

            CalendarDays.Clear();
            foreach (var vm in rebuilt)
            {
                CalendarDays.Add(vm);
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    private static void AddEntry(
        Dictionary<DateOnly, List<CalendarEntryViewModel>> byDay,
        DateOnly day,
        CalendarEntryViewModel entry)
    {
        if (!byDay.TryGetValue(day, out var list))
        {
            byDay[day] = list = new List<CalendarEntryViewModel>();
        }

        list.Add(entry);
    }
}
