using System.Globalization;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.UI;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// 月历格子里的一条可点条目：一条事项，或一个 Active 目标的 DDL。
///
/// 【为什么事项和目标 DDL 合成一种 VM】
/// 格子里它们都占一行、都能点、都参与「最多 2 条 + +N」的截断和按优先级排序；
/// 如果分成两种集合，排序要合并两次、截断要各算各的，很容易把 +N 算错。
/// 用 Kind 区分点击后的去向（编辑弹窗 / 目标页），显示差异只有文案和颜色。
///
/// 【2026-12-22 第一单：排序 / 截断 / 日常 / Done 收进 Core 的 CalendarAgenda】
/// 这个类现在只是把 Core 的 <see cref="CalendarAgendaEntry"/> 包成可绑定的界面对象；
/// 「谁排前面、谁被 +N 折叠、哪些算日常」全部在 CalendarAgenda.Plan 里（纯函数、冒烟可断言）。
///
/// 【为什么颜色在 VM 里算，而不是 XAML 里写死】
/// 目标 DDL 用主色和事项区分，这些跟着主题走，
/// 和 ItemViewModel.Skin 同一条规矩：颜色统一从 AppColors 取，
/// 主题切换时 LoadCalendarAsync 重建这些 VM，颜色就跟着新主题重算。
/// （已完成不再进格，IsDone 路径保留只为兼容旧绑定/旧断言。）
/// </summary>
public sealed class CalendarEntryViewModel
{
    private CalendarEntryViewModel(CalendarAgendaEntry agenda, Item? item)
    {
        Agenda = agenda;
        Item = item;
    }

    /// <summary>Core 的纯数据形态：文案、时刻、日常 / 完成标记、排序 tie-break 都在里面。</summary>
    public CalendarAgendaEntry Agenda { get; }

    public CalendarEntryKind Kind => Agenda.Kind;

    /// <summary>格子里那行字（含 ⚑ / ◇ / HH:mm）。文案规则在 Core 的 CalendarText。</summary>
    public string Text => Agenda.Text;

    /// <summary>原始标题（排序/提示用，不带标记）。</summary>
    public string Title => Agenda.Title;

    /// <summary>已完成（按规则不占格，正常不会出现在格子里）。</summary>
    public bool IsDone => Agenda.IsDone;

    /// <summary>日常重复（每天 / 工作日 / 周末 / 每月）：不列标题，只在「日常 N」里计数。</summary>
    public bool IsRoutine => Agenda.IsRoutine;

    public bool IsGoalDeadline => Kind == CalendarEntryKind.GoalDeadline;

    /// <summary>没有钟点的条目（没有 StartAt 也没有 DueAt）——只在理论上存在；VM 不把无时刻条目放进月历。</summary>
    public bool IsAllDay => Agenda.MinuteOfDay < 0;

    /// <summary>本地时刻换算成分钟（0–1439）；没有钟点为 -1。排序在 Core 里做。</summary>
    public int MinuteOfDay => Agenda.MinuteOfDay;

    /// <summary>点它要打开编辑弹窗的那条日程；目标 DDL 为 null。</summary>
    public Item? Item { get; }

    /// <summary>目标 DDL 对应的目标 id；普通事项为 null。</summary>
    public Guid? GoalId => Agenda.GoalId;

    public Color TextColor => IsDone
        ? AppColors.Faint
        : IsGoalDeadline ? AppColors.Primary : AppColors.Text;

    public TextDecorations Decorations => IsDone ? TextDecorations.Strikethrough : TextDecorations.None;

    public static CalendarEntryViewModel FromItem(Item item)
    {
        var kind = item.StartAt is not null
            ? CalendarEntryKind.Timed
            : item.Shape == ItemShape.DeadlineOnly
                ? CalendarEntryKind.Deadline
                : CalendarEntryKind.DayTask;

        var moment = item.StartAt ?? item.DueAt;
        var minute = moment is { } m ? ToMinuteOfDay(m) : -1;

        var agenda = new CalendarAgendaEntry
        {
            Kind = kind,
            Text = CalendarText.ItemLabel(item.Title, item.Shape, item.StartAt, item.DueAt),
            Title = item.Title,
            MinuteOfDay = minute,
            // 日常识别只认数据模型：CompletionMode=PerOccurrence 或 RRule 非空（CalendarAgenda.IsRoutine）。
            IsRoutine = CalendarAgenda.IsRoutine(item),
            IsDone = item.Status == ItemStatus.Done,
            SortOrder = item.SortOrder,
            ItemId = item.Id
        };

        return new CalendarEntryViewModel(agenda, item);
    }

    public static CalendarEntryViewModel FromGoal(Guid goalId, string name, DateTimeOffset deadline)
    {
        var agenda = new CalendarAgendaEntry
        {
            Kind = CalendarEntryKind.GoalDeadline,
            Text = CalendarText.GoalLabel(name, deadline),
            Title = name,
            MinuteOfDay = ToMinuteOfDay(deadline),
            IsRoutine = false,
            IsDone = false,
            SortOrder = 0,
            GoalId = goalId
        };

        return new CalendarEntryViewModel(agenda, item: null);
    }

    private static int ToMinuteOfDay(DateTimeOffset moment)
    {
        var local = moment.ToLocalTime();
        return local.Hour * 60 + local.Minute;
    }

    /// <summary>
    /// 同一天内的展示顺序：直接委托 Core 的 <see cref="CalendarAgenda.CompareForDisplay"/>。
    ///
    /// 【口径已变（2026-12-22 第一单）】
    /// 旧顺序是「无时间待办在前 → 按时刻 → 事项在目标前」，那是「当天清单的缩印」口径；
    /// 现在是「硬事地图」：① 截止（事项 / 目标 DDL）→ ② 有具体时刻的一次性安排 → ③ 无时间待办。
    /// CalendarDayViewModel 走 CalendarAgenda.Plan 时已经排好；这个方法保留给旧调用方 / 对照用。
    /// </summary>
    public static int CompareForDay(CalendarEntryViewModel a, CalendarEntryViewModel b) =>
        CalendarAgenda.CompareForDisplay(a.Agenda, b.Agenda);
}

/// <summary>
/// 月历的一格：日期 + 当天最多 2 条重点 + 一行小计（+N 在日期行右侧、日常 N 在格底）。
///
/// 【压缩规则不在这里】
/// 「哪些显示 / 哪些折成 +N / 日常几条 / Done 不占格」全在 Core 的 CalendarAgenda.Plan；
/// 这里只把计划结果摆成可绑定的属性。这样冒烟不引用 App 也能逐条断言这套口径。
///
/// 【为什么格子的颜色也在这里算】
/// 今天高亮、过去/相邻月淡显都取决于「今天是哪天」和「这一格是不是本月」，
/// 用 XAML DataTrigger 也能做，但颜色要同时管深/浅两套主题、还要和 AppColors 对齐；
/// 在 VM 里按 AppColors 算一次，XAML 只绑一个颜色属性，反而更少坑。
/// </summary>
public sealed class CalendarDayViewModel
{
    /// <summary>每格最多显示的重点条数；多出来的折成 +N（口径在 CalendarAgenda.MaxFocusEntries）。</summary>
    public const int MaxEntries = CalendarAgenda.MaxFocusEntries;

    /// <summary>今天的高亮色。固定主色（不跟深色档变浅）：白字压在浅蓝上会看不清。</summary>
    private static readonly Color TodayAccent = Color.FromArgb("#3F6FB5");

    public CalendarDayViewModel(MonthDay day, DateOnly today, IReadOnlyList<CalendarEntryViewModel> entries)
    {
        Date = day.Date;
        Row = day.Row;
        Col = day.Col;
        InMonth = day.InMonth;
        IsToday = day.Date == today;
        IsPast = day.Date < today;

        // 淡显：不是本月（相邻月填充格）或已经过去。今天永远既不淡也不是相邻月。
        IsDimmed = !IsToday && (!InMonth || IsPast);

        // 压缩规则走 Core 唯一出处：Done 不占格、日常只计数、重点按优先级取前 2 条，其余进 +N。
        var plan = CalendarAgenda.Plan(entries.Select(e => e.Agenda).ToList());
        var byAgenda = new Dictionary<CalendarAgendaEntry, CalendarEntryViewModel>(
            entries.Count, ReferenceEqualityComparer.Instance);
        foreach (var entry in entries)
        {
            byAgenda[entry.Agenda] = entry;
        }

        Entries = plan.Shown.Select(a => byAgenda[a]).ToList();
        MoreCount = plan.MoreCount;
        RoutineCount = plan.RoutineCount;

        DayText = day.Date.Day.ToString(CultureInfo.InvariantCulture);
        DayTooltip = day.Date.ToString("M月d日 dddd", new CultureInfo("zh-CN"));

        DayTextColor = IsToday
            ? Colors.White
            : IsDimmed ? AppColors.Muted : AppColors.Text;
        DayFontAttributes = IsToday ? FontAttributes.Bold : FontAttributes.None;
        DayBadgeBackgroundColor = IsToday ? TodayAccent : Colors.Transparent;

        CellBackgroundColor = IsToday
            ? (AppColors.IsDark ? Color.FromArgb("#1B2A3A") : Color.FromArgb("#EAF2FD"))
            : Colors.Transparent;
        CellStrokeColor = IsToday
            ? TodayAccent
            : (AppColors.IsDark ? Color.FromArgb("#2E2E2E") : Color.FromArgb("#E6E9ED"));
        CellStrokeThickness = IsToday ? 1.5 : 1;

        // 相邻月的填充格整格更淡一点：能看见日期、能点，但不抢本月。
        CellOpacity = InMonth ? 1 : 0.55;
    }

    public DateOnly Date { get; }

    /// <summary>在 6×7 网格里的行（0–5）。绑定到 Grid.Row。</summary>
    public int Row { get; }

    /// <summary>在 6×7 网格里的列（0–6，周一 = 0）。绑定到 Grid.Column。</summary>
    public int Col { get; }

    public bool InMonth { get; }

    public bool IsToday { get; }

    public bool IsPast { get; }

    /// <summary>日期数字是否淡显（相邻月或过去）。</summary>
    public bool IsDimmed { get; }

    public string DayText { get; }

    public string DayTooltip { get; }

    /// <summary>这一格实际显示的重点（最多 2 条，已按「截止 → 定时 → 无时间待办」排好；不含日常与已完成）。</summary>
    public IReadOnlyList<CalendarEntryViewModel> Entries { get; }

    /// <summary>没显示出来的非日常重点条数（+N，只数非日常没显示的）。</summary>
    public int MoreCount { get; }

    public bool HasMore => MoreCount > 0;

    public string MoreText => $"+{MoreCount}";

    /// <summary>当天未完成的日常条数（日常 N；不含 Done，不进 +N）。</summary>
    public int RoutineCount { get; }

    public bool HasRoutine => RoutineCount > 0;

    /// <summary>小灰字「日常 N」（没有日常时 IsVisible=false，不占高度）。</summary>
    public string RoutineText => $"日常 {RoutineCount}";

    /// <summary>日常 N 的颜色：次要说明灰（和 +N 同一档）。</summary>
    public Color RoutineTextColor => AppColors.Muted;

    /// <summary>空白日：没有重点、没有 +N、没有日常——留白，不写「无安排」。</summary>
    public bool IsEmpty => Entries.Count == 0 && MoreCount == 0 && RoutineCount == 0;

    public Color DayTextColor { get; }

    public FontAttributes DayFontAttributes { get; }

    public Color DayBadgeBackgroundColor { get; }

    public Color CellBackgroundColor { get; }

    public Color CellStrokeColor { get; }

    public double CellStrokeThickness { get; }

    public double CellOpacity { get; }

    public Color MoreTextColor => AppColors.Muted;
}
