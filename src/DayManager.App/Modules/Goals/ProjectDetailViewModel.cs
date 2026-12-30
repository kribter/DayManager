using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;
using DayManager.App.Services.Data;

namespace DayManager.App.ViewModels;

/// <summary>
/// 一个大任务的详情页：它下面所有子任务的清单。
///
/// 【为什么要有这一页，光有列表页不够吗】
/// 列表页给的是"做到 60%"，那是总结，不指向任何动作。
/// 打开这一页要回答的是"那我接下来该做哪一条"。
/// 差一个层次：百分比让人满意或者焦虑，清单让人动手。
///
/// 【为什么子任务可以打勾，项目本身没有完成按钮】
/// 需求 2.4：大任务只是容器。底下八条只做了三条，
/// 上面却显示"已完成"，那就是一个假的正反馈——
/// 而假的正反馈比没有反馈更伤，它会让人在真的没做完时以为做完了。
/// </summary>
public partial class ProjectDetailViewModel : ObservableObject
{
    private readonly IProjectStore _projects;
    private readonly IItemStore _items;
    private readonly ItemActionService _actions;

    private Guid _projectId;

    public ProjectDetailViewModel(
        IProjectStore projects,
        IItemStore items,
        ItemActionService actions,
        AchievementRepository? achievements = null)
    {
        _projects = projects;
        _items = items;
        _actions = actions;
        _achievements = achievements;

        // AI 在对话里给这个项目加了任务，这一页要跟着变。
        WeakReferenceMessenger.Default.Register<ItemsChangedMessage>(
            this,
            (_, _) => _ = LoadCommand.ExecuteAsync(null));
    }

    private readonly AchievementRepository? _achievements;

    public ObservableCollection<ItemViewModel> Items { get; } = new();

    /// <summary>
    /// 这个项目下的「收获」（挂在这些任务上的成就），按发生时间倒序。
    ///
    /// 【为什么按任务查而不是给成就加 ProjectId】
    /// 成就属于"做成了那件事"的瞬间，它天然挂在任务上；
    /// 项目只是任务的容器。多一个 ProjectId 就多一处要保持同步的东西
    /// （任务换项目时成就跟不跟），而按任务批量查是一句话的事。
    /// </summary>
    public ObservableCollection<Achievement> Achievements { get; } = new();

    [ObservableProperty]
    public partial bool HasAchievements { get; set; }

    /// <summary>
    /// 导航带过来的项目 id。
    ///
    /// 【为什么类型是 string 而不是 Guid】
    /// Shell 的查询参数（?projectId=xxx）在 URL 里只能是字符串，
    /// QueryProperty 会直接赋值，类型不对会抛异常。
    /// 所以这里收字符串，再自己转。
    /// </summary>
    [ObservableProperty]
    public partial string ProjectIdText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double ProgressRatio { get; set; }

    [ObservableProperty]
    public partial string TargetText { get; set; } = string.Empty;

    /// <summary>
    /// 目标日期的**原值**（本地时间，日期粒度）。
    ///
    /// 【为什么除了 TargetText 还要留一份】
    /// TargetText 是给人看的那句"还剩 12 天"，已经丢掉了具体是哪一天。
    /// 改日期的时候日历要停在原来那天上（在这天上微调比重挑一次省事），
    /// 只有"还剩几天"这个数字推不回日期。列表页的卡片也是同样的理由留了一份。
    /// </summary>
    [ObservableProperty]
    public partial DateTime? TargetDate { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>输入框里正在打的子任务标题。</summary>
    [ObservableProperty]
    public partial string NewTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; } = true;

}
