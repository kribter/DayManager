using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Modules.Chat;
using DayManager.App.Modules.Schedule;
using DayManager.App.UI.Messages;
using DayManager.Core.Common;
using DayManager.Data.Modules.Goals;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// 目标页的大脑：进行中 / 已达成 / 先放下三堆卡片，以及卡片上所有动作。
///
/// 【这一页和日程页的分工】
/// 日程页回答「今天做什么」；这一页回答「那件跨天的大事，走到哪了，下一段是什么」。
/// 目标本身不占今天清单、不因过期滚进今天、不催——所以这里没有完成率、没有倒计时压力，
/// 只有路标、当前站、已走过和下一段。
///
/// 【为什么所有动作做完都整页 LoadAsync】
/// 每个写操作都可能改变卡片归属（先放下 → 先放下段；做完了 → 已走过 + 下一段清空；
/// 排到 → 「已排到 12月22日」），这些变化分散在仓储的不同方法里。
/// 与其在界面上逐项猜哪张卡的哪个字段变了，不如统一重查——一个人就几个目标，毫秒级。
/// 唯一保留的就地状态是「已走过」折叠（_walkedExpanded），重载时按目标 Id 传回新卡片。
///
/// 【为什么要订阅 ItemsChangedMessage】
/// 对话里让 AI 建目标 / 改路标 / 换下一段 / 排段后，ChatViewModel 发 ItemsChangedMessage。
/// 不能指望切回这一页时 OnAppearing 一定会触发（Shell 切页不保证），
/// 所以和日程页、大任务页一样：谁改数据谁通知，这一页听到就重载。
/// </summary>
public partial class GoalsViewModel : ObservableObject
{
    private readonly GoalRepository _goals;
    private readonly IItemStore _items;
    private readonly ItemRepository _itemRepo;
    private readonly DayClock _clock;
    private readonly DayManager.Data.Modules.Achievements.AchievementRepository? _achievements;

    /// <summary>LoadAsync 串行化：切页 + 消息 + 动作回调可能同时触发重载，不能让旧的查询结果盖掉新的。</summary>
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>哪些目标的「已走过」是展开的（重建卡片时恢复；否则点一次折叠再一操作又收回去了）。</summary>
    private readonly HashSet<Guid> _walkedExpanded = new();

    public GoalsViewModel(GoalRepository goals, IItemStore items, ItemRepository itemRepo, DayClock clock,
        DayManager.Data.Modules.Achievements.AchievementRepository? achievements = null)
    {
        _goals = goals;
        _items = items;
        _itemRepo = itemRepo;
        _clock = clock;
        _achievements = achievements;

        // AI 在对话里改了目标 / 路标 / 下一段 / 排了日程 → 这一页立刻跟着变（理由见类注释）。
        WeakReferenceMessenger.Default.Register<ItemsChangedMessage>(this, (_, _) => _ = LoadAsync());

        // 路标颜色、卡片色是在 C# 里按主题算的（GoalMilestoneChip）；换主题后重载一次才不是深浅混搭。
        WeakReferenceMessenger.Default.Register<ThemeChangedMessage>(this, (_, _) => _ = LoadAsync());

        // 日界改了 / 跨过日界后，「原定……，已过」的判定会变；重载一次。
        WeakReferenceMessenger.Default.Register<DayBoundaryChangedMessage>(this, (_, _) => _ = LoadAsync());
    }

    /// <summary>进行中：主线，永远展开。</summary>
    public ObservableCollection<GoalCardViewModel> ActiveGoals { get; } = new();

    /// <summary>已达成：收在下面，默认折叠。</summary>
    public ObservableCollection<GoalCardViewModel> AchievedGoals { get; } = new();

    /// <summary>先放下（Archived）：不删、不算失败；随时可以重新拾起。</summary>
    public ObservableCollection<GoalCardViewModel> PausedGoals { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AchievedToggleText))]
    public partial bool IsAchievedExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PausedToggleText))]
    public partial bool IsPausedExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>第一次加载完成前不显示空态，避免打开页面时闪一下「还没有目标」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActiveEmpty))]
    [NotifyPropertyChangedFor(nameof(ActiveEmptyTitle))]
    public partial bool IsLoaded { get; set; }

    public bool HasAchieved => AchievedGoals.Count > 0;

    public bool HasPaused => PausedGoals.Count > 0;

    public bool ShowActiveEmpty => IsLoaded && ActiveGoals.Count == 0;

    /// <summary>
    /// 进行中为空时的那一句。
    /// 「一个目标都没有」和「还有已达成 / 先放下的，只是进行中空了」是两回事：
    /// 后者说「还没有目标」会把做过的事一起抹掉（和日程页「全做完却说今天还没有安排」同一个坑）。
    /// </summary>
    public string ActiveEmptyTitle => AchievedGoals.Count == 0 && PausedGoals.Count == 0
        ? "还没有目标。"
        : "现在没有进行中的目标。";

    public string AchievedHeaderText => $"已达成 ({AchievedGoals.Count})";

    public string PausedHeaderText => $"先放下 ({PausedGoals.Count})";

    /// <summary>折叠按钮的字。后缀用小写 v，同大任务页：不用字体里可能缺的字形（▾ / ›）。</summary>
    public string AchievedToggleText => IsAchievedExpanded ? "收起 v" : "展开 v";

    public string PausedToggleText => IsPausedExpanded ? "收起 v" : "展开 v";

    /// <summary>
    /// 重新读取全部目标并重建三堆卡片。
    ///
    /// 【为什么直接用 LoadAsync 而不是只靠 LoadCommand】
    /// 消息回调、动作完成后的刷新、OnAppearing 都会来这里；SemaphoreSlim 串行化，
    /// 保证「先发起的旧查询」不会在「后发起的新查询」之后落地把界面盖回旧数据。
    /// </summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            IsBusy = true;

            var all = await _goals.GetAllAsync();

            // 「已排到 12月22日 09:00」要读挂着的那条日程；只给进行中的目标查，数量很少。
            var linked = new Dictionary<Guid, Item>();
            foreach (var goal in all)
            {
                if (goal.Status != ProjectStatus.Active || goal.NextStepItemId is not { } itemId)
                {
                    continue;
                }

                var item = await _itemRepo.GetByIdAsync(itemId);
                if (item is not null)
                {
                    linked[goal.Id] = item;
                }
            }

            // 已经不在的目标不再保留折叠状态。
            var liveIds = all.Select(g => g.Id).ToHashSet();
            _walkedExpanded.RemoveWhere(id => !liveIds.Contains(id));

            ActiveGoals.Clear();
            AchievedGoals.Clear();
            PausedGoals.Clear();

            foreach (var goal in all)
            {
                var card = new GoalCardViewModel(
                    goal, _clock, linked.GetValueOrDefault(goal.Id), _walkedExpanded.Contains(goal.Id));

                switch (goal.Status)
                {
                    case ProjectStatus.Active:
                        ActiveGoals.Add(card);
                        break;

                    case ProjectStatus.Achieved:
                        AchievedGoals.Add(card);
                        break;

                    default:
                        // Archived，以及旧数据里可能出现的未知状态：都归「先放下」——不丢目标。
                        PausedGoals.Add(card);
                        break;
                }
            }

            IsLoaded = true;

            // 下面这些都是计算属性，集合变了不会自动通知。
            OnPropertyChanged(nameof(HasAchieved));
            OnPropertyChanged(nameof(HasPaused));
            OnPropertyChanged(nameof(ShowActiveEmpty));
            OnPropertyChanged(nameof(ActiveEmptyTitle));
            OnPropertyChanged(nameof(AchievedHeaderText));
            OnPropertyChanged(nameof(PausedHeaderText));
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
        finally
        {
            IsBusy = false;
            _loadGate.Release();
        }
    }

    /// <summary>收起 / 展开「已达成」段。</summary>
    [RelayCommand]
    private void ToggleAchieved() => IsAchievedExpanded = !IsAchievedExpanded;

    /// <summary>收起 / 展开「先放下」段。</summary>
    [RelayCommand]
    private void TogglePaused() => IsPausedExpanded = !IsPausedExpanded;

    /// <summary>右上角「+ 新目标」：打开新建弹窗。</summary>
    [RelayCommand]
    private async Task NewGoalAsync()
    {
        try
        {
            await OpenEditorAsync(null);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>「编辑 / 重排」：打开编辑弹窗（改名、为什么、DDL、路标顺序、增删）。</summary>
    [RelayCommand]
    private async Task EditGoalAsync(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        try
        {
            await OpenEditorAsync(card.Goal);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    private async Task OpenEditorAsync(Goal? goal)
    {
        // 不直接把 onSaved 传给页面：ViewModel 自己知道「保存完该重载哪一页」，
        // 页面只管把弹窗关掉。删目标也是同一个回调（onSaved 在这里的含义是「目标数据变了」）。
        var vm = new GoalEditViewModel(_goals, goal, () => _ = LoadAsync());
        await Shell.Current.Navigation.PushModalAsync(new GoalEditPage(vm));
    }

    /// <summary>「已走过」折叠：只影响这一张卡；状态记在 _walkedExpanded，重载后仍保持展开。</summary>
    [RelayCommand]
    private void ToggleWalked(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        card.IsWalkedExpanded = !card.IsWalkedExpanded;
        if (card.IsWalkedExpanded)
        {
            _walkedExpanded.Add(card.Id);
        }
        else
        {
            _walkedExpanded.Remove(card.Id);
        }
    }

    /// <summary>
    /// 「排到…」：把当前下一段排成一条普通日程（挂在这个目标下）。
    ///
    /// 【P2-2：已经排过、还没做完的那条 → 编辑它，不再新建】
    /// NextStepItemId 指向的日程若还在、状态是 Pending / InProgress，就直接打开这条日程的编辑弹窗
    /// （改期 / 改说明都改原条）；只有没排过、指向的日程已删 / 已完成 / 已跳过 / 已放弃时才新建。
    /// 这和 AI 的 schedule_next_step（仓储 ScheduleNextStepAsync 复用未完成的那条）是同一个口径：
    /// 连点两次「排到…」不会冒出两条日程。若指向的日程已完成，说明这一步已经做完了 —— 走新建
    /// （旧日程原样保留，是用户的事实）。
    ///
    /// 【为什么复用 ItemEditPage 而不是自己写一个日期选择】
    /// 下一段排进去之后就是一条普通日程：要能定时、能到点提醒、出现在今天清单和月历。
    /// 用同一个新建弹窗，形态 / 日期 / 时刻 / 预计分钟的规矩和手动新建完全一致，不另造一套。
    /// 保存成功会把新日程 Id 带回来，挂成目标的「下一段日程」；之后在日程页勾完成，
    /// 仓储的 OnItemCompletedAsync 会自动把这一段落进「已走过」。
    ///
    /// 【为什么 onSaved 和 onSavedWithId 各自都触发一次重载】
    /// ItemEditPage 保存时先回调 onSavedWithId（挂链接的异步操作）、再回调 onSaved。
    /// 两次都可能早于挂链接写完，所以 LinkAndReloadAsync 在链接完成后再重载一次；
    /// LoadAsync 有闸门串行化，最终落地的必然是「链接完成之后」的那次读取。
    /// 编辑已有日程时 ItemEditPage 也会回调 onSavedWithId（带回原 Id），挂回同一条链接即可。
    ///
    /// 【N-3：下一段的说明（notes）也带进弹窗】
    /// 新建时把 next.Notes 预填进备注；编辑已有日程时备注用那条日程自己的（本来就是它带着的）。
    /// </summary>
    [RelayCommand]
    private async Task ScheduleNextStepAsync(GoalCardViewModel? card)
    {
        if (card is null || card.NextStep is not { } next)
        {
            return;
        }

        try
        {
            var goalId = card.Id;

            // P2-2：挂着的日程还在且没做完 → 编辑原条（改期复用）；否则走新建。
            // 用注入的 ItemRepository 按 id 取（IItemStore 没有 GetByIdAsync；这里也不为它加方法）。
            Item? existing = null;
            if (card.Goal.NextStepItemId is { } linkedItemId)
            {
                existing = await _itemRepo.GetByIdAsync(linkedItemId);
                if (existing is not null && existing.Status is not (ItemStatus.Pending or ItemStatus.InProgress))
                {
                    existing = null;
                }
            }

            await Shell.Current.Navigation.PushModalAsync(new ItemEditPage(
                existing,
                _items,
                () => _ = LoadAsync(),
                projectId: goalId,
                prefillTitle: next.Title,
                prefillEstimate: next.EstimateMinutes,
                onSavedWithId: itemId => _ = LinkAndReloadAsync(goalId, itemId),
                prefillNotes: next.Notes));
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>「换一段」/「拆小一点」/「自己写一段」共用：写新的一步 → SetNextStepAsync → 重载。</summary>
    /// <param name="card">哪张卡。</param>
    /// <param name="promptTitle">弹框标题（换一段 / 拆小一点 / 自己写一段）。</param>
    /// <param name="message">弹框里问的那句话。</param>
    /// <param name="placeholder">输入框占位提示。</param>
    /// <param name="keepMeta">是否沿用旧下一段的备注 / 预计分钟（换一段、拆小一点沿用；自己写一段不沿用）。</param>
    private async Task PromptNextStepAsync(
        GoalCardViewModel? card, string promptTitle, string message, string placeholder, bool keepMeta)
    {
        if (card is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        try
        {
            var old = card.NextStep;
            var text = await page.DisplayPromptAsync(
                promptTitle,
                message,
                "好",
                "取消",
                placeholder: placeholder,
                initialValue: old?.Title ?? string.Empty);

            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var title = text.Trim();
            var next = keepMeta
                ? new GoalNextStep { Title = title, Notes = old?.Notes, EstimateMinutes = old?.EstimateMinutes }
                : new GoalNextStep { Title = title };

            await _goals.SetNextStepAsync(card.Id, next);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>换一段：同一件事换一种做法（备注 / 预计分钟沿用；标题变了仓储会自动清掉旧日程链接，旧日程不删）。</summary>
    [RelayCommand]
    private Task ChangeNextStepAsync(GoalCardViewModel? card) =>
        PromptNextStepAsync(card, "换一段", "现在要做的这一小步是？", "比如：读完 2 篇文献", keepMeta: true);

    /// <summary>拆小一点：把当前这一小步再切小到能马上开始（同样沿用备注 / 预计分钟）。</summary>
    [RelayCommand]
    private Task ShrinkNextStepAsync(GoalCardViewModel? card) =>
        PromptNextStepAsync(card, "拆小一点", "小到能马上开始：这一步改成什么？", "比如：只读摘要，写 3 行笔记", keepMeta: true);

    /// <summary>还没有下一段时「自己写一段」：让用户不靠 AI 也能迈出下一步。</summary>
    [RelayCommand]
    private Task WriteNextStepAsync(GoalCardViewModel? card) =>
        PromptNextStepAsync(card, "自己写一段", "现在要做的这一小步是？", "比如：读完 2 篇文献", keepMeta: false);

    /// <summary>「做完了」：下一段落进已走过；挂着的那条日程若还没完成，仓储会顺手勾完成。</summary>
    [RelayCommand]
    private async Task CompleteNextStepAsync(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        try
        {
            await _goals.CompleteNextStepAsync(card.Id);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 「先放下」：Archived，不删、不算失败，路标 / 已走过都在，随时能重新拾起。
    /// 不弹确认——这是可逆的日常操作，不是失败仪式（设计稿 §3.4）。
    /// 放完自动展开「先放下」段：否则卡片一下从进行中消失，用户会以为被删了。
    /// </summary>
    [RelayCommand]
    private async Task PauseGoalAsync(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        try
        {
            await _goals.SetStatusAsync(card.Id, ProjectStatus.Archived);
            IsPausedExpanded = true;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>「重新拾起」：先放下 / 已达成 → 进行中；路标和已走过原样都在。</summary>
    [RelayCommand]
    private async Task PickUpGoalAsync(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        try
        {
            await _goals.SetStatusAsync(card.Id, ProjectStatus.Active);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 「已达成」= 就这样，够了。提前结束也算，不必走完所有路标。
    /// 这一步把目标收进「已达成」的归档段，所以先确认一次（「再想想」是默认的退路），
    /// 达成后自动展开「已达成」段，让用户看见它落在了哪里。
    /// </summary>
    [RelayCommand]
    private async Task AchieveGoalAsync(GoalCardViewModel? card)
    {
        if (card is null)
        {
            return;
        }

        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        try
        {
            var ok = await page.DisplayAlertAsync(
                "已达成",
                $"「{card.Name}」就这样算达成了？不用走完所有路标，你觉得够了就是够了。",
                "就这样，够了",
                "再想想");

            if (!ok)
            {
                return;
            }

            await _goals.SetStatusAsync(card.Id, ProjectStatus.Achieved);
            if (_achievements is not null)
            {
                var addFootprint = await page.DisplayAlertAsync(
                    "目标已达成",
                    $"要把「{card.Name}」记入足迹吗？",
                    "记入足迹",
                    "先不用");
                if (addFootprint)
                {
                    await _achievements.AddAsync(
                        $"达成目标：{card.Name}",
                        source: AchievementSource.User,
                        category: AchievementCategory.DoneThing);
                }
            }

            IsAchievedExpanded = true;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>排到日程后把新日程挂成「下一段日程」；完成（或失败）后再重载一次，让「已排到…」显示出来。</summary>
    private async Task LinkAndReloadAsync(Guid goalId, Guid itemId)
    {
        try
        {
            await _goals.LinkNextStepItemAsync(goalId, itemId);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }

        await LoadAsync();
    }

    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

    private static async Task ReportErrorAsync(Exception ex)
    {
        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync("出错了", ex.Message, "好");
        }
    }
}
