using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Schedule;
using DayManager.App.Modules.Time;
using DayManager.App.UI.Messages;
using DayManager.Core.Modules.Goals;
using DayManager.Core.Modules.Schedule;
using DayManager.Data.Modules.Schedule;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// ProjectDetailViewModel 的一部分（树行装配与缩进）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ProjectDetailViewModel
{
    // ---------- 一层层往下挂 ----------
    //
    // 界面上只有一个输入框。默认把新条目挂在大任务这一层；
    // 点某个阶段行的「往里加」，就把这条挂到那个阶段下面，
    // 于是「大任务 → 第 1 章 → 基本知识 / 做题 / 真题」不用第二个入口。
    // 容器只是 ParentTaskId 指向的一条普通记录，不是另一张表、也不是新类型。

    /// <summary>当前要挂到哪个阶段下；null = 挂在大任务顶层。</summary>
    [ObservableProperty]
    public partial Guid? ParentStageId { get; set; }

    /// <summary>当前父阶段的标题，只用于输入框提示语。</summary>
    [ObservableProperty]
    public partial string ParentStageTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsAddingStage { get; set; }

    public bool HasParentStage => ParentStageId is not null;

    public string AddPlaceholder => IsAddingStage
        ? (HasParentStage ? $"往「{ParentStageTitle}」里加一个阶段……" : "给这一层起个名字……")
        : (HasParentStage ? $"往「{ParentStageTitle}」里加一条……" : "加一条子任务，回车就能加上");

    /// <summary>
    /// 挂靠提示条那句话。
    ///
    /// 【为什么在 C# 里拼好，不用 XAML 的 StringFormat】
    /// StringFormat='...{0}...' 里的花括号在 markup extension 里是特殊字符，
    /// 而这项目被「XAML 写错 = 编译 0 错 0 警、运行时整页炸」坑过一次（TimePage）。
    /// 一句话宁可在 VM 里算好，也不往 XAML 里塞可能被误解析的语法。
    /// </summary>
    public string ParentStageLabel => $"往「{ParentStageTitle}」里加";

    /// <summary>形态按钮上的字。只用 ASCII，别用字体里可能缺字形的箭头。</summary>
    public string AddKindText => IsAddingStage ? "加阶段 v" : "加任务 v";

    private void NotifyAddUi()
    {
        OnPropertyChanged(nameof(HasParentStage));
        OnPropertyChanged(nameof(AddPlaceholder));
        OnPropertyChanged(nameof(ParentStageLabel));
        OnPropertyChanged(nameof(AddKindText));
    }

    partial void OnParentStageIdChanged(Guid? value) => NotifyAddUi();
    partial void OnParentStageTitleChanged(string value) => NotifyAddUi();
    partial void OnIsAddingStageChanged(bool value) => NotifyAddUi();

    partial void OnProjectIdTextChanged(string value)
    {
        if (Guid.TryParse(value, out var id))
        {
            _projectId = id;

            // 不能在属性 setter 里 await（属性没有异步版本），
            // 用 _ = 触发一次加载：这一页进来就是要把内容显示出来，
            // 早一秒晚一秒不影响正确性。
            _ = LoadCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        if (IsBusy || _projectId == Guid.Empty)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var items = await _projects.GetItemsAsync(_projectId);

            // 平铺的记录在这里组装成带层级的行：缩进表达层级，
            // 容器行只显示下级进度、没有完成按钮。组装是 Core 的纯函数，
            // 界面不自己再推一遍「谁挂在谁下面」。
            var rows = ProjectTree.Flatten(items);

            Items.Clear();
            foreach (var row in rows)
            {
                var vm = new ItemViewModel(row.Item)
                {
                    Depth = row.Depth,
                    IsContainer = ItemAxes.IsContainer(row.Item)
                };

                // 详情页不给形态词：这里每一行都在同一个项目下，
                // 层级已经由缩进和「几 / 几 件完成」说清楚了，
                // 每行再加一个「今天」只会和缩进抢位置。
                vm.HideShapeLabel();

                Items.Add(vm);
            }

            // 收获：这个项目下任务挂着的成就。失败不影响页面其他部分。
            if (_achievements is not null)
            {
                try
                {
                    var list = await _achievements.GetByItemIdsAsync(items.Select(x => x.Id).ToList());

                    Achievements.Clear();
                    foreach (var a in list)
                    {
                        Achievements.Add(a);
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("加载项目收获", ex);
                }
            }

            HasAchievements = Achievements.Count > 0;
            IsEmpty = Items.Count == 0;
            RefreshStageProgress();
            UpdateProgress();

            // 项目名单独取一次：GetItemsAsync 只给了任务，没带项目实体。
            var summary = (await _projects.GetActiveWithProgressAsync())
                .FirstOrDefault(x => x.Id == _projectId);

            if (summary is not null)
            {
                Name = summary.Name;
                TargetDate = summary.TargetDate?.ToLocalTime().DateTime;
                TargetText = BuildTargetText(summary.TargetDate);
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 打勾 / 取消打勾。
    ///
    /// 【为什么这里不重新查数据库】
    /// 打勾只影响这一行，重查整个列表会让滚动位置跳回去，
    /// 而"勾完一条想接着勾下一条"是最常见的连续动作。
    /// 只更新这一行，列表纹丝不动。
    /// </summary>
    [RelayCommand]
    private async Task ToggleCompleteAsync(ItemViewModel item)
    {
        try
        {
            // 跟日程页走同一个方法（ToggleDoneAsync）：
            // 勾完成的那一刻要把这段计时结算进 ActualMinutes，
            // 否则大任务页里做完的事就没有实际用时，AI 排程还是照你的乐观估计来。
            var updated = await _items.ToggleDoneAsync(item.Id);

            if (updated is not null)
            {
                item.Update(updated);
                RefreshStageProgress();
                UpdateProgress();
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 启动 / 暂停。
    ///
    /// 【为什么详情页也要有这个按钮】
    /// 在这儿看大任务进度的人，下一步往往就是"开工做一条"。
    /// 还要切回日程页才能开始的话，这一趟切换本身就是拖延的温床。
    /// 命令的实现跟日程页指向同一个仓库方法，行为必然一致。
    /// </summary>
    [RelayCommand]
    private async Task ToggleStartPauseAsync(ItemViewModel item)
    {
        try
        {
            var updated = await _items.ToggleStartPauseAsync(item.Id);

            if (updated is not null)
            {
                item.Update(updated);
                UpdateProgress();
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 在大任务下自己加一条子任务。
    ///
    /// 【为什么这个入口必须存在】
    /// 大任务页原先只能看、只能删：加子任务只能回对话页让 AI 建，或者去日程页加完再想办法挂过来
    /// （实际是挂不过来的，日程页加的东西不属于任何项目）。
    /// 后果是"自己开一个容器"这条路只走了一半——能建壳，装不进去东西。
    /// 而 AI 不可用的时候（离线、后端没起），这条路就彻底断了。
    ///
    /// 【为什么加完默认排在今天】
    /// 沿用 <see cref="ItemRepository.AddAsync"/> 那条老规矩：没有具体时间的待办会被无限期推迟。
    /// 挂到今天，它今晚回顾时会逼你面对它——要么做，要么改期，要么删，不能装看不见。
    /// 代价是它会立刻出现在今天的日程清单里；这是刻意的，不是疏漏。
    ///
    /// 【为什么要广播 ItemsChangedMessage】
    /// 它会进今天的清单。不广播的话，切回日程页看到的是加之前的样子，
    /// 用户会以为"刚才那一条没加上"。
    /// </summary>
    [RelayCommand]
    private async Task AddSubtaskAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTitle) || _projectId == Guid.Empty)
        {
            return;
        }

        try
        {
            if (IsAddingStage)
            {
                // 阶段性目标是容器：没有完成按钮、不进今日清单、进度由下级汇总。
                // 复用数据层现成入口，界面不碰 Shape / CompletionMode。
                await _items.AddContainerAsync(NewTitle.Trim(),
                    parentTaskId: ParentStageId, projectId: _projectId);
            }
            else
            {
                // 不能走 AddToDayAsync：那个入口把 projectId 写死成 null，
                // 新加的叶子就不属于这个项目，GetItemsAsync 按 ProjectId 查不到它。
                //
                // 【keepNoDueAt 必须给 true：这是 11-22 22:00 实测出来的坑】
                // AddAsync 有个兜底：没给时间就默认截止到当晚 23:59，
                // 本意是防止用户在日程页随手加的事被无限推迟。
                // 但详情页加的是**项目结构**，不是今天的待办——用上那个兜底，
                // 每加一条子任务它就带着"今天到期"跳进日程页的清单，
                // 用户会看到 1.1 / 1.2 / 1.3 全都排在今天，而他从没定过日期。
                // 所以这里明确说"别替我挂到今天"，让它真的空着。
                await _items.AddAsync(NewTitle.Trim(), projectId: _projectId,
                    parentTaskId: ParentStageId, shape: ItemShape.DayTask,
                    keepNoDueAt: true);
            }

            // 不清输入框内容的理由和日程页一致：加完之后通常还要接着加下一条。
            // 挂靠的阶段也留着：连着往同一章里加三条，不该每加一条重选一次。
            NewTitle = string.Empty;

            await LoadAsync();
            WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>输入框左边那个小按钮：在「加任务 / 加阶段」之间切。</summary>
    [RelayCommand]
    private void ToggleAddKind() => IsAddingStage = !IsAddingStage;

    /// <summary>
    /// 点某个阶段行的「往里加」：把它设成当前父阶段。
    /// 只有容器行会显示这个按钮（IsContainer），叶子行点不到。
    /// </summary>
    [RelayCommand]
    private void PickParentStage(ItemViewModel item)
    {
        if (item is null || !item.IsContainer)
        {
            return;
        }

        ParentStageId = item.Id;
        ParentStageTitle = item.Title;
    }

    /// <summary>回到顶层：清空挂靠的阶段。</summary>
    [RelayCommand]
    private void ClearParentStage()
    {
        ParentStageId = null;
        ParentStageTitle = string.Empty;
    }

}
