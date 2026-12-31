using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.App.Modules.Schedule;
using DayManager.App.UI.Controls;
using DayManager.App.UI.Messages;
using DayManager.Core.Modules.Goals;

namespace DayManager.App.Modules.Goals;

/// <summary>
/// ProjectDetailViewModel 的一部分（改目标日期）。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ProjectDetailViewModel
{
    // ================= 改目标日期 =================

    /// <summary>
    /// 日期面板要不要显示。
    ///
    /// 【为什么这一页也要这个入口】
    /// 原来只有列表页的「更多」里能改，于是想调一天期限得先返回、找到那张卡片、
    /// 再点两层菜单。而人真正会想改日期的时刻，往往就是打开这一页看见
    /// "还剩 2 天、底下还有 7 条没做"的那一刻——入口不在这里，等于没有。
    ///
    /// 【为什么面板本身不用再写一遍】
    /// 用的是 <see cref="UI.Controls.DatePickerSheet"/>，和列表页同一个控件。
    /// 各写一遍的话，以后调样式、改措辞要记得改两处，而漏掉一处的表现是
    /// 同一个动作在两个页面长得不一样——不报错，只是不像一个软件。
    /// </summary>
    [ObservableProperty]
    public partial bool IsDatePanelVisible { get; set; }

    /// <summary>日历上当前选中的那天。初值在 <see cref="OpenDatePanel"/> 里按原目标日期算。</summary>
    [ObservableProperty]
    public partial DateTime EditingDate { get; set; } = DateTime.Today.AddDays(1);

    /// <summary>日历能往前翻到哪。</summary>
    public DateTime EarliestDate => DateTime.Today;

    /// <summary>
    /// 打开面板。
    ///
    /// 【为什么初值取"原目标日期"和"明天"里较晚的那个】
    /// 已经有目标的：停在原来那天，改的时候是在原基础上微调。
    /// 没有目标、或者原目标已经过期的：从明天开始——
    /// 一个已经过期的日子还选在日历上，看着像"你上次定的就是这个"。
    /// </summary>
    [RelayCommand]
    private void OpenDatePanel()
    {
        var today = DateTime.Today;
        var existing = TargetDate?.Date;

        EditingDate = existing is null || existing.Value < today
            ? today.AddDays(1)
            : existing.Value;

        IsDatePanelVisible = true;
    }

    /// <summary>把日历上选的那天存下去。</summary>
    [RelayCommand]
    private async Task ConfirmDateAsync()
    {
        if (_projectId == Guid.Empty)
        {
            return;
        }

        IsDatePanelVisible = false;

        try
        {
            await _projects.SetTargetDateAsync(_projectId, DateOnly.FromDateTime(EditingDate));

            // 重查一次而不是就地改 TargetText：那句"还剩几天"是由 summary 算出来的，
            // 在内存里再算一遍等于把同一套算法抄第二份。
            await LoadAsync();

            // 列表页卡片上的"还剩 X 天"也要跟着变。
            // 自己也会收到这条消息、再查一次，代价是一次多余的读——数据量是一个人用的，不为它加排除逻辑。
            WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>清掉目标日期（还没想好什么时候做完）。</summary>
    [RelayCommand]
    private async Task ClearDateAsync()
    {
        if (_projectId == Guid.Empty)
        {
            return;
        }

        IsDatePanelVisible = false;

        try
        {
            await _projects.SetTargetDateAsync(_projectId, null);
            await LoadAsync();
            WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>快捷日期：3 天后 / 一周后 / 两周后 / 一个月后。</summary>
    [RelayCommand]
    private void PickQuickDate(string code)
    {
        var today = DateTime.Today;

        EditingDate = code switch
        {
            "3d" => today.AddDays(3),
            "1w" => today.AddDays(7),
            "2w" => today.AddDays(14),
            "1m" => today.AddMonths(1),
            _ => EditingDate
        };
    }

    /// <summary>什么都不改，收起面板。</summary>
    [RelayCommand]
    private void CancelDate() => IsDatePanelVisible = false;

    /// <summary>子任务的"更多"菜单，和日程页共用同一套。</summary>
    [RelayCommand]
    private async Task ShowActionsAsync(ItemViewModel item)
    {
        await _actions.ShowMenuAsync(item, LoadAsync);
    }

    /// <summary>
    /// 返回列表页。
    ///
    /// 【为什么这一页要自己做一个返回按钮】
    /// 系统导航栏那个返回箭头太小、太浅，而这一页没有别的出口——
    /// 用过一次被困住的经历之后，这个按钮必须显眼。位置在标题旁边（见 XAML）。
    ///
    /// 【为什么兜了两层】
    /// GoToAsync("..") 是常规路径；万一它失败（路由状态被别的导航改过），
    /// 再退一步用导航栈的 Pop。两次都不成才报错。
    /// 出口这种东西宁可多写三行，也不能只有一条路。
    /// </summary>
    [RelayCommand]
    private async Task BackAsync()
    {
        try
        {
            await Shell.Current.GoToAsync("..");
        }
        catch
        {
            try
            {
                await Shell.Current.Navigation.PopAsync();
            }
            catch (Exception ex)
            {
                await ReportErrorAsync(ex);
            }
        }
    }

    /// <summary>
    /// 容器行那句「1 / 3 件完成」就地重算，不重查数据库。
    /// 打勾只改一行，滚动位置不该跳；但容器进度在别的行上，
    /// 所以拿当前内存里的记录再算一次，两全。
    /// </summary>
    private void RefreshStageProgress()
    {
        var progress = ProjectTree.StageProgressOf(Items.Select(x => x.Item).ToList());
        foreach (var vm in Items)
        {
            if (!vm.IsContainer)
            {
                continue;
            }

            var (done, total) = progress.GetValueOrDefault(vm.Id);
            vm.StageProgressText = total == 0
                ? "还没有子任务"
                : $"{done} / {total} 件完成";
        }
    }

    private void UpdateProgress()
    {
        //
        // 口径和列表页保持一致：只数叶子、放弃的不算分母。
        // 容器自己没有完成按钮，把它算进分母会让同一件事算两次（父一条 + 子若干条），
        // 进度条永远走不到 100%。两处算法不一样的话，
        // 同一个项目在列表页显示 60%、进来显示 75%，用户只会觉得这软件算不明白。
        //
        var leaves = Items.Where(x => x.IsLeaf).ToList();
        var active = leaves.Count(x => x.Item.Status != ItemStatus.Abandoned);
        var done = leaves.Count(x => x.IsDone);

        ProgressRatio = active == 0 ? 0 : (double)done / active;
        ProgressText = active == 0
            ? "这个大任务还没有任务"
            : $"{done} / {active} 件完成";
    }

    private static string BuildTargetText(DateTimeOffset? targetDate)
    {
        if (targetDate is null)
        {
            return "还没定什么时候做完";
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        var target = DateOnly.FromDateTime(targetDate.Value.ToLocalTime().DateTime);
        var days = target.DayNumber - today.DayNumber;

        return days switch
        {
            > 0 => $"还剩 {days} 天",
            0 => "今天就是最后一天",
            _ => $"已过期 {-days} 天"
        };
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
