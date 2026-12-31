using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Common;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 目标页上的一张目标卡。
///
/// 【为什么要有这一层，不把 Goal 直接绑到界面上】
/// 界面要的是「原定 12月22日，已过」「已走 2 / 5 站」「已排到 12月22日 09:00」这种人话；
/// 数据库给的是 UTC 时刻、路标数组和一个日程 Id。翻译放在这里，
/// XAML 只负责显示，不用在绑定里算日期、拆路标、拼进度。
///
/// 【为什么路标 / 已走过用重建而不是就地改】
/// 目标页的每个写操作（点已到、换下一段、排到、先放下……）在仓储里都是整条目标读回，
/// 读回来的路标顺序、当前站、已走过都可能变。与其在界面上逐项猜哪里变了，
/// 不如整页重建卡片——一个人手里就几个目标，重查一次是毫秒级，
/// 而「显示旧进度」是最容易让用户以为没保存的坏体验。
/// 唯一需要保留的就地状态是「已走过」折叠：重建卡片时由 GoalsViewModel 传回来。
/// </summary>
public partial class GoalCardViewModel : ObservableObject
{
    /// <summary>无具体时刻的截止日落在当天 23:59:59.999；到这一刻之前都算「还没到」。</summary>
    private static readonly TimeSpan EndOfDayThreshold = new(23, 59, 59);

    public GoalCardViewModel(Goal goal, DayClock clock, Item? linkedItem = null, bool walkedExpanded = false)
    {
        Goal = goal;
        Id = goal.Id;
        Name = goal.Name;
        Why = goal.Why?.Trim() ?? string.Empty;
        Status = goal.Status;
        IsWalkedExpanded = walkedExpanded;

        var (deadlineText, isOverdue) = BuildDeadlineText(goal.Deadline, clock, DateTimeOffset.Now);
        DeadlineText = deadlineText;
        IsOverdue = isOverdue;

        // 【为什么 CurrentStop 不用 Goal.CurrentStop 而在这里再数一遍】
        // 「当前站」在界面上的含义是「第一个还没完成的路标」——全部完成时不该有任何一枚
        // 显示成当前站（否则会和「✓」撞在同一枚上）。这里按 Done 自己数，
        // 保证「第 x / y 站」与路标上的 ● 是同一套判断，不会一个显示 5/5、一个还标着第 5 站是当前。
        var milestones = goal.Milestones as IReadOnlyList<GoalMilestone> ?? Array.Empty<GoalMilestone>();
        var total = milestones.Count;
        var doneCount = 0;
        var firstUndone = -1;

        for (var i = 0; i < total; i++)
        {
            if (milestones[i].Done)
            {
                doneCount++;
            }
            else if (firstUndone < 0)
            {
                firstUndone = i;
            }
        }

        for (var i = 0; i < total; i++)
        {
            var m = milestones[i];
            Milestones.Add(new GoalMilestoneChip(m.Title, m.Done, i == firstUndone));
        }

        HasMilestones = total > 0;
        if (total > 0)
        {
            var stop = firstUndone >= 0 ? firstUndone + 1 : total;
            PositionText = $"你在这：第 {stop} / {total} 站 · 已走 {doneCount} / {total} 站";
        }

        BuildWalked(goal, milestones);
        BuildNextStep(goal, linkedItem);
    }

    public Goal Goal { get; }

    public Guid Id { get; }

    public string Name { get; }

    /// <summary>「为什么 / 终点」一句；没填就是空串，整行不显示。</summary>
    public string Why { get; }

    public bool HasWhy => Why.Length > 0;

    public ProjectStatus Status { get; }

    public bool IsActive => Status == ProjectStatus.Active;

    public bool IsArchived => Status == ProjectStatus.Archived;

    public bool IsAchieved => Status == ProjectStatus.Achieved;

    /// <summary>截止文案：截止 12月25日 18:00 / 截止 12月25日 / 没定截止 / 原定 12月22日，已过。</summary>
    public string DeadlineText { get; }

    /// <summary>
    /// DDL 过了只是事实，不标红（设计稿 §3.4）：卡片上它和别的截止文案一样是灰色小字，
    /// 只把措辞换成「原定……，已过」。这个属性留给测试 / 后续样式用。
    /// </summary>
    public bool IsOverdue { get; }

    public ObservableCollection<GoalMilestoneChip> Milestones { get; } = new();

    public bool HasMilestones { get; }

    public bool HasNoMilestones => !HasMilestones;

    /// <summary>「你在这：第 3 / 5 站 · 已走 2 / 5 站」；没有路标时为空串、不显示。</summary>
    public string PositionText { get; } = string.Empty;

    public bool HasPosition => PositionText.Length > 0;

    public ObservableCollection<string> WalkedLines { get; } = new();

    public bool HasWalked => WalkedLines.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WalkedHeaderText))]
    public partial bool IsWalkedExpanded { get; set; }

    public string WalkedHeaderText => IsWalkedExpanded
        ? $"已走过 ({WalkedLines.Count}) · 收起 v"
        : $"已走过 ({WalkedLines.Count}) · 展开 v";

    /// <summary>下一段区域只在「进行中」的卡片上出现（已达成 / 先放下不显示操作）。</summary>
    public bool ShowNextStepSection => IsActive;

    public bool HasNextStep { get; private set; }

    public bool HasNoNextStep { get; private set; }

    public string NextStepTitle { get; private set; } = string.Empty;

    /// <summary>「约 25 分钟 · 已排到 12月22日 09:00」这种一行摘要。</summary>
    public string NextStepMeta { get; private set; } = string.Empty;

    /// <summary>当前下一段（没有下一段时为 null）；「排到…」「换一段」要从这里拿标题和预计分钟。</summary>
    public GoalNextStep? NextStep { get; private set; }

    /// <summary>进行中才有「先放下」「已达成」；已达成 / 先放下都可以「重新拾起」。</summary>
    public bool CanPause => IsActive;

    public bool CanAchieve => IsActive;

    public bool CanPickUp => !IsActive;

    /// <summary>
    /// 截止文案。
    ///
    /// 【过期为什么不标红】
    /// 设计稿 §3.4：断了几天 / DDL 过了，不标红、不滚进今天；「原定 12-22，已过」+ 改时间 / 先放下 / 继续。
    /// 红字把「事实」读成「失败」，而这个软件想避免的正是那种挫败感。
    ///
    /// 【无具体时刻的 DDL 用哪个「今天」判过期】
    /// 按 DayClock 的日界：凌晨 2 点（日界 4 点）时仍算前一天，23:59 的截止还没「过」。
    /// 带具体时刻的 DDL 按时刻本身判——18:00 过了就是过了，这是用户填进去的事实。
    /// </summary>
    private static (string Text, bool Overdue) BuildDeadlineText(
        DateTimeOffset? deadline, DayClock clock, DateTimeOffset now)
    {
        if (deadline is null)
        {
            return ("没定截止", false);
        }

        var local = deadline.Value.ToLocalTime();
        var hasTime = local.TimeOfDay < EndOfDayThreshold;

        var overdue = hasTime
            ? deadline.Value <= now
            : clock.Today > DateOnly.FromDateTime(local.DateTime);

        if (overdue)
        {
            var original = hasTime ? $"{local:M月d日} {local:HH:mm}" : $"{local:M月d日}";
            return ($"原定 {original}，已过", true);
        }

        var text = hasTime ? $"{local:M月d日} {local:HH:mm}" : $"{local:M月d日}";
        return ($"截止 {text}", false);
    }

    /// <summary>
    /// 已走过 = 当前点亮的已完成路标 + 仓储里记下的已做段 / 已删路标。
    ///
    /// 【为什么两处都要收】
    /// 路标是计划里「走到哪了」的节点；Walked 是「真做过的那些小步 / 被拿掉但做完了的旧路标」。
    /// 设计稿 §3.4 的第一条原则是只改未来、不抹过去——「已走过」就是过去那一栏。
    /// 仓储把被删掉的已完成路标追加进 Walked，所以这里两处合起来才是完整的过去。
    /// （若将来仓储也把已点亮的当前路标写进 Walked，按 Id 去重，避免同一站出现两遍。）
    /// </summary>
    private void BuildWalked(Goal goal, IReadOnlyList<GoalMilestone> milestones)
    {
        var litMilestoneIds = new HashSet<Guid>();
        foreach (var m in milestones)
        {
            if (!m.Done)
            {
                continue;
            }

            litMilestoneIds.Add(m.Id);
            WalkedLines.Add(FormatWalked(m.Title, m.DoneAt));
        }

        var walked = goal.Walked as IReadOnlyList<GoalWalkedStep> ?? Array.Empty<GoalWalkedStep>();
        var seenWalkedIds = new HashSet<Guid>();
        foreach (var w in walked)
        {
            if (string.IsNullOrWhiteSpace(w.Title))
            {
                continue;
            }

            if (w.Kind == "milestone" && litMilestoneIds.Contains(w.Id))
            {
                continue;
            }

            if (w.Id != Guid.Empty && !seenWalkedIds.Add(w.Id))
            {
                continue;
            }

            WalkedLines.Add(FormatWalked(w.Title, w.DoneAt));
        }
    }

    /// <summary>「✓ 定题 · 12月18日」；没有 DoneAt 的旧数据就只写站名，不编一个日期。</summary>
    private static string FormatWalked(string title, DateTimeOffset? doneAt) =>
        doneAt is null ? $"✓ {title}" : $"✓ {title} · {doneAt.Value.ToLocalTime():M月d日}";

    /// <summary>
    /// 下一段 + 它有没有被排进日程。
    ///
    /// 【为什么「已排到」要读那条日程，而不是只看 NextStepItemId 非空】
    /// 链接 Id 只说明「挂过一条日程」；用户想知道的是排到了哪天几点。
    /// 所以 GoalsViewModel 会按 NextStepItemId 把那条日程读出来传进来，这里翻译成
    /// 「已排到 12月22日 09:00」/「已排到 12月22日」。读不到（被删了）就老实说「还没排进日程」。
    /// </summary>
    private void BuildNextStep(Goal goal, Item? linkedItem)
    {
        var next = goal.NextStep;
        HasNextStep = next is not null && !string.IsNullOrWhiteSpace(next.Title);
        HasNoNextStep = ShowNextStepSection && !HasNextStep;

        if (!HasNextStep || next is null)
        {
            return;
        }

        NextStep = next;
        NextStepTitle = next.Title.Trim();

        var parts = new List<string>(2);
        if (next.EstimateMinutes is > 0)
        {
            parts.Add($"约 {next.EstimateMinutes.Value} 分钟");
        }

        parts.Add(DescribeSchedule(goal, linkedItem));
        NextStepMeta = string.Join(" · ", parts);
    }

    private static string DescribeSchedule(Goal goal, Item? linkedItem)
    {
        if (goal.NextStepItemId is null || linkedItem is null)
        {
            return "还没排进日程";
        }

        var anchor = linkedItem.StartAt ?? linkedItem.DueAt;
        if (anchor is null)
        {
            return "已排进日程";
        }

        var local = anchor.Value.ToLocalTime();

        // 定时条目（StartAt）一定有具体时刻；只有截止日的条目，23:59:59.999 表示「没有具体时刻」。
        var hasTime = linkedItem.StartAt is not null || local.TimeOfDay < EndOfDayThreshold;

        return hasTime
            ? $"已排到 {local:M月d日} {local:HH:mm}"
            : $"已排到 {local:M月d日}";
    }
}
