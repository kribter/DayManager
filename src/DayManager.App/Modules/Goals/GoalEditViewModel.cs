using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Data.Modules.Goals;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 路标编辑里的一行：这一站叫什么、到没到、能不能上移 / 下移。
///
/// 【为什么 Id / DoneAt 单独留着】
/// 保存时要把「原来那枚路标」原样带回去（Id 对上，已完成的日期才不会丢、改名不会变成删旧建新）。
/// 新建的行 Id 在加进来时就给一个新 Guid——不把「生成 Id」留给仓储：
/// 这样不管仓储怎么处理空 Id，都不会出现多行都是 Guid.Empty 撞在一起。
/// </summary>
public partial class GoalMilestoneEditRow : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool Done { get; set; }

    /// <summary>原来那枚路标点亮的时间；新勾上的由仓储补 now（这里留 null）。</summary>
    public DateTimeOffset? DoneAt { get; init; }

    [ObservableProperty]
    public partial bool CanMoveUp { get; set; }

    [ObservableProperty]
    public partial bool CanMoveDown { get; set; }
}

/// <summary>
/// 新建 / 编辑目标的弹窗大脑。
///
/// 【为什么编辑保存是「四次写」而不是一个 UpdateGoal】
/// 仓储按 plan §3.1 拆成了 Rename / SetWhy / SetDeadline / SetMilestones 四个独立入口
/// （AI 工具那边也是分项改）。编辑弹窗一次把四项都提交：没改的也原样写回，
/// 值相同就是一次无害的幂等写；这样不用在界面上追踪「哪一项脏了」。
///
/// 【路标为什么要保留 Id / DoneAt】
/// 只改未来、不抹过去：改个名字、挪个顺序，原来点亮的已完成状态和日期都得跟着那一站走。
/// 被删掉且已完成的旧路标，仓储会自动收进 Walked（已走过），这边不需要另做什么。
/// </summary>
public partial class GoalEditViewModel : ObservableObject
{
    /// <summary>路标上限（设计稿 §3.2 建议 3–5 个粗阶段；最多 8 个，再多就不是「粗路标」了）。</summary>
    public const int MaxMilestones = 8;

    /// <summary>新建时预置的空行数：3–5 个粗阶段是建议值，先摆 3 行，省得每行都要点一次「加一站」。</summary>
    public const int DefaultNewMilestoneRows = 3;

    private static readonly TimeSpan EndOfDay = new TimeSpan(23, 59, 59) + TimeSpan.FromMilliseconds(999);

    private readonly GoalRepository _goals;
    private readonly Goal? _original;
    private readonly Action? _onSaved;

    /// <param name="goals">目标仓储。</param>
    /// <param name="goal">null = 新建；传进来 = 编辑这一条。</param>
    /// <param name="onSaved">保存 / 删除成功后回调（目标页用它重新加载）。</param>
    public GoalEditViewModel(GoalRepository goals, Goal? goal, Action? onSaved = null)
    {
        _goals = goals;
        _original = goal;
        _onSaved = onSaved;

        // 新建时也先给日期控件一个真实日期（默认一周后）：DatePicker 的 Date 绑到 null 会显示
        // 「选择日期」占位，用户把「有截止日」打开后看到的应该是一个具体日子，而不是还要再点一次。
        DeadlineDate = DateTime.Today.AddDays(7);

        if (goal is null)
        {
            for (var i = 0; i < DefaultNewMilestoneRows; i++)
            {
                MilestoneRows.Add(new GoalMilestoneEditRow());
            }
        }
        else
        {
            Name = goal.Name;
            Why = goal.Why ?? string.Empty;
            HasDeadline = goal.Deadline is not null;

            var local = goal.Deadline?.ToLocalTime();
            DeadlineDate = local?.Date ?? DateTime.Today.AddDays(7);

            // 23:59:59.999 是「没填具体时刻」的占位（见 plan §3.1）；编辑时照样显示成空，
            // 不然用户会以为当时真填了个 23:59。真的填了 23:59:00 的，保留成「23:59」。
            var timeOfDay = local?.TimeOfDay;
            DeadlineTimeText = timeOfDay is { } t && t < EndOfDay
                ? t.ToString(@"hh\:mm", CultureInfo.InvariantCulture)
                : string.Empty;

            foreach (var m in goal.Milestones)
            {
                MilestoneRows.Add(new GoalMilestoneEditRow
                {
                    Id = m.Id,
                    Title = m.Title,
                    Done = m.Done,
                    DoneAt = m.DoneAt
                });
            }
        }

        RefreshMilestoneState();
    }

    public bool IsNew => _original is null;

    public bool IsEditing => _original is not null;

    public string Title => IsNew ? "新建目标" : "编辑目标";

    public string SaveText => IsNew ? "创建" : "保存";

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Why { get; set; } = string.Empty;

    /// <summary>有没有截止日。关掉 = 保存时清空 DDL（连同时刻）。</summary>
    [ObservableProperty]
    public partial bool HasDeadline { get; set; }

    [ObservableProperty]
    public partial DateTime? DeadlineDate { get; set; }

    /// <summary>HH:mm，可空；留空 = 当天 23:59:59.999（只定到日，不显示具体时刻）。</summary>
    [ObservableProperty]
    public partial string DeadlineTimeText { get; set; } = string.Empty;

    public ObservableCollection<GoalMilestoneEditRow> MilestoneRows { get; } = new();

    public bool HasNoMilestones => MilestoneRows.Count == 0;

    public bool CanAddMilestone => MilestoneRows.Count < MaxMilestones;

    public string MilestoneCountText => $"{MilestoneRows.Count} / {MaxMilestones}";

    /// <summary>校验；返回 null = 通过，否则是给用户看的一句话。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "先给这个目标起个名字。";
        }

        if (HasDeadline && !string.IsNullOrWhiteSpace(DeadlineTimeText) && !TryParseTime(DeadlineTimeText, out _))
        {
            return "时刻填 HH:mm 的样子（比如 18:00）；不想定到几点就把时刻留空。";
        }

        return null;
    }

    /// <summary>
    /// 保存。新建走 CreateAsync；编辑把四项原样写回，再交给 onSaved 让目标页重载。
    /// 名称 / 时刻的校验由 <see cref="Validate"/> 先做（页面保存按钮里先调）；
    /// 这里再抛 ArgumentException 是兜底，不指望界面上走到。
    /// </summary>
    public async Task SaveAsync()
    {
        var name = Name.Trim();
        var why = string.IsNullOrWhiteSpace(Why) ? null : Why.Trim();
        var deadline = BuildDeadline();
        var milestones = BuildMilestones();

        if (_original is null)
        {
            // 新建只给「目标 + 路标」，下一段留空：设计稿 §3.3 是「AI 给路标 + 第一段」，
            // 手动新建时先让人把地图画出来，下一段可以在卡片上自己写，也可以之后让 AI 拆。
            await _goals.CreateAsync(name, why, deadline, milestones, null);
        }
        else
        {
            var id = _original.Id;
            await _goals.RenameAsync(id, name);
            await _goals.SetWhyAsync(id, why);
            await _goals.SetDeadlineAsync(id, deadline);
            await _goals.SetMilestonesAsync(id, milestones);
        }

        _onSaved?.Invoke();
    }

    /// <summary>
    /// 删除这个目标。只删目标本身，不动已排的日程（设计稿 §3.4 / plan §5：不偷偷删日程）。
    /// 二次确认在页面里做（删除不可逆，必须让用户当场看到「日程会留着」）。
    /// </summary>
    public async Task DeleteAsync()
    {
        if (_original is null)
        {
            return;
        }

        await _goals.DeleteAsync(_original.Id);
        _onSaved?.Invoke();
    }

    [RelayCommand]
    private void AddMilestone()
    {
        if (MilestoneRows.Count >= MaxMilestones)
        {
            return;
        }

        MilestoneRows.Add(new GoalMilestoneEditRow());
        RefreshMilestoneState();
    }

    [RelayCommand]
    private void MoveUp(GoalMilestoneEditRow? row)
    {
        if (row is null)
        {
            return;
        }

        var index = MilestoneRows.IndexOf(row);
        if (index <= 0)
        {
            return;
        }

        // 用 Remove + Insert 而不是 Move：BindableLayout 对 Move 的支持在各平台上不一致，
        // 删了重插最稳；集合就几行，重建的代价可以忽略。
        MilestoneRows.RemoveAt(index);
        MilestoneRows.Insert(index - 1, row);
        RefreshMilestoneState();
    }

    [RelayCommand]
    private void MoveDown(GoalMilestoneEditRow? row)
    {
        if (row is null)
        {
            return;
        }

        var index = MilestoneRows.IndexOf(row);
        if (index < 0 || index >= MilestoneRows.Count - 1)
        {
            return;
        }

        MilestoneRows.RemoveAt(index);
        MilestoneRows.Insert(index + 1, row);
        RefreshMilestoneState();
    }

    [RelayCommand]
    private void RemoveMilestone(GoalMilestoneEditRow? row)
    {
        if (row is null || !MilestoneRows.Remove(row))
        {
            return;
        }

        RefreshMilestoneState();
    }

    /// <summary>上移 / 下移按钮的可用状态、计数、空态、「+ 加一站」是否还能点，一起刷新。</summary>
    private void RefreshMilestoneState()
    {
        for (var i = 0; i < MilestoneRows.Count; i++)
        {
            MilestoneRows[i].CanMoveUp = i > 0;
            MilestoneRows[i].CanMoveDown = i < MilestoneRows.Count - 1;
        }

        OnPropertyChanged(nameof(HasNoMilestones));
        OnPropertyChanged(nameof(CanAddMilestone));
        OnPropertyChanged(nameof(MilestoneCountText));
    }

    /// <summary>
    /// 拼出截止时刻：日期 + 时刻（本地时区）。时刻留空 → 当天 23:59:59.999。
    /// 这里假定 <see cref="Validate"/> 已经拦过非法时刻；解析失败返回 null 只作为兜底。
    /// </summary>
    public DateTimeOffset? BuildDeadline()
    {
        if (!HasDeadline)
        {
            return null;
        }

        var time = EndOfDay;
        if (!string.IsNullOrWhiteSpace(DeadlineTimeText))
        {
            if (!TryParseTime(DeadlineTimeText, out time))
            {
                return null;
            }
        }

        var day = DateOnly.FromDateTime(DeadlineDate ?? DateTime.Today);
        var local = day.ToDateTime(TimeOnly.FromTimeSpan(time));
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>
    /// 把编辑行变成仓储要的 GoalMilestone 列表：完全空白的行直接丢掉（不保存、不报错），
    /// 因为新建时预置了 3 行空行——用户只填 1 行或者只想先建个空目标，都不该被拦。
    /// </summary>
    private List<GoalMilestone> BuildMilestones()
    {
        var result = new List<GoalMilestone>();
        foreach (var row in MilestoneRows)
        {
            var title = row.Title?.Trim() ?? string.Empty;
            if (title.Length == 0)
            {
                continue;
            }

            result.Add(new GoalMilestone
            {
                Id = row.Id == Guid.Empty ? Guid.NewGuid() : row.Id,
                Title = title,
                Done = row.Done,
                // 取消点亮时把日期也清掉；点亮但原来是空日期的，交给仓储补 now。
                DoneAt = row.Done ? row.DoneAt : null
            });
        }

        return result;
    }

    /// <summary>解析「HH:mm」（也容忍全角冒号 / 点号、一位小时）；拒绝 24:00、12:60 这类。</summary>
    private static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        var raw = (text ?? string.Empty).Trim().Replace('：', ':').Replace('.', ':').Replace('。', ':');
        var match = Regex.Match(raw, @"^(\d{1,2}):(\d{2})$");
        if (!match.Success)
        {
            return false;
        }

        var hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (hour is < 0 or > 23 || minute is < 0 or > 59)
        {
            return false;
        }

        time = new TimeSpan(hour, minute, 0);
        return true;
    }
}
