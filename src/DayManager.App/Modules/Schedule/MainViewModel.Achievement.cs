using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.Core.Entities;
using DayManager.Core.Modules.Achievements;
using DayManager.Data.Modules.Achievements;

namespace DayManager.App.Modules.Schedule;

/// <summary>
/// MainViewModel 的一部分（勾完成时的成就候选）。
///
/// 【为什么只在勾完成这一处触发】
/// 设计定稿（2026-12-04 F）：学习类任务勾完给一个**可改的候选**，普通勾完成不给。
/// 判据在 Core（<see cref="AchievementSuggestion"/>），这里只负责"问一句、存一下"。
/// </summary>
public partial class MainViewModel
{
    private readonly AchievementRepository? _achievements;

    /// <summary>候选浮层开没开。</summary>
    [ObservableProperty]
    public partial bool IsAchievementPromptOpen { get; set; }

    /// <summary>候选文案（可能就是「学会了并查集」，也可能被他改成别的）。</summary>
    [ObservableProperty]
    public partial string AchievementCandidate { get; set; } = string.Empty;

    /// <summary>这条候选挂在哪条任务上（存关联用；也可能为空）。</summary>
    private Guid? _achievementItemId;

    /// <summary>这次提示对应哪条任务，避免同一轮里连点两次弹两次。</summary>
    private Guid? _achievementOfferedFor;

    /// <summary>勾完成之后调：够条件就弹候选。</summary>
    private void OfferAchievement(Item item)
    {
        if (_achievements is null || _achievementOfferedFor == item.Id)
        {
            return;
        }

        var candidate = AchievementSuggestion.Suggest(item);

        if (candidate is null)
        {
            return;
        }

        _achievementOfferedFor = item.Id;
        _achievementItemId = item.Id;
        AchievementCandidate = candidate;
        IsAchievementPromptOpen = true;
    }

    /// <summary>「记下来」：按候选文案入库。</summary>
    [RelayCommand]
    private async Task SaveAchievementCandidateAsync()
    {
        var title = AchievementCandidate?.Trim() ?? string.Empty;

        if (title.Length == 0 || _achievements is null)
        {
            IsAchievementPromptOpen = false;
            return;
        }

        try
        {
            await _achievements.AddAsync(title, relatedItemId: _achievementItemId);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }

        IsAchievementPromptOpen = false;
    }

    /// <summary>「改一下」：先改成他的话，再入库。</summary>
    [RelayCommand]
    private async Task EditAchievementCandidateAsync()
    {
        var page = Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;
        if (page is null)
        {
            return;
        }

        var edited = await page.DisplayPromptAsync(
            "记成什么",
            "按你的话说一遍。",
            accept: "记下来",
            cancel: "算了",
            initialValue: AchievementCandidate,
            maxLength: 100);

        if (string.IsNullOrWhiteSpace(edited))
        {
            return;
        }

        AchievementCandidate = edited.Trim();
        await SaveAchievementCandidateAsync();
    }

    /// <summary>「不用」：这次不记，今天也不再为这条问。</summary>
    [RelayCommand]
    private void DismissAchievementPrompt() => IsAchievementPromptOpen = false;
}
