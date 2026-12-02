using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// ProjectsViewModel 的一部分（选目标日期（日历浮层））。
///
/// 【为什么拆】2026-12-02：一个类上千行之后，改一处要先把整个文件读一遍。
/// 分部类不改任何调用点，只换文件位置。
/// </summary>
public partial class ProjectsViewModel
{
    // ================= 选目标日期 =================

    /// <summary>
    /// 日历面板要不要显示。
    ///
    /// 【为什么做成页面上浮出来的一层，而不是继续用文字输入框】
    /// 最早这里是让人手打"2026-11-20"或"11月20日"再解析，
    /// 理由是"MAUI 没有跨平台日期弹窗"。但 DatePicker 一直都在（日程页顶部就用它），
    /// 所谓没有弹窗，指的是没有`await DisplaySomething()` 这样一行就能弹的东西——
    /// 日历控件本身从来就有。
    /// 于是打成 HTTP 的成本被甩给了用户：他要记住格式、可能打错、打错了还得看一句"没认出来"。
    /// 而"什么时候做完"这件事的正确交互就是看着日历点一下——
    /// 它不是一个要凭空想出来的字符串，是在一格里挑一个格子。
    ///
    /// 【为什么是浮层而不是跳到一个新页面】
    /// 定了日期之后人要看的是"现在还剩几天"，那张卡片就在浮层底下。
    /// 跳走再回来，中间多一次导航和一次"我刚才在看哪个来着"。
    /// </summary>
    [ObservableProperty]
    public partial bool IsDatePanelVisible { get; set; }

    /// <summary>面板标题：正在给哪个项目改日期。写清楚它，避免改错对象。</summary>
    [ObservableProperty]
    public partial string EditingProjectName { get; set; } = string.Empty;

    /// <summary>
    /// 日历上当前选中的那天。
    ///
    /// 【为什么初值取"原目标日期"和"明天"里较晚的那个】
    /// 已经有目标的：选中那天，改的时候是在原基础上微调，而不是从头挑一次。
    /// 没有目标、或者原目标已经过期的：从明天开始——
    /// 一个已经过期的日期还在日历上被选中，看起来像"你上次定的就是这个"。
    /// </summary>
    [ObservableProperty]
    public partial DateTime EditingDate { get; set; } = DateTime.Today.AddDays(1);

    /// <summary>日历能往前翻到哪。目标日期选到过去没有意义。</summary>
    public DateTime EarliestDate => DateTime.Today;

    /// <summary>正在改日期的那张卡片。命令之间靠它记住改的是谁。</summary>
    private ProjectCardViewModel? _editingCard;

    /// <summary>
    /// 打开面板。
    ///
    /// 【为什么这个是 void 而不是 async】
    /// 面板打开后要一直待着等用户点日期、点确定，那是另外两个命令的事。
    /// 这里 await 不到什么——它会一路 await 到天荒地老，把整条命令链挂住。
    /// </summary>
    private void ShowDatePicker(ProjectCardViewModel card)
    {
        _editingCard = card;
        EditingProjectName = card.Name;

        var today = DateTime.Today;
        var existing = card.TargetDate?.Date;

        EditingDate = existing is null || existing.Value < today
            ? today.AddDays(1)
            : existing.Value;

        IsDatePanelVisible = true;
    }

    /// <summary>把日历上选的那天存下去。</summary>
    [RelayCommand]
    private async Task ConfirmDateAsync()
    {
        if (_editingCard is null)
        {
            IsDatePanelVisible = false;
            return;
        }

        var card = _editingCard;
        IsDatePanelVisible = false;
        _editingCard = null;

        try
        {
            await _projects.SetTargetDateAsync(card.Id, DateOnly.FromDateTime(EditingDate));
            await LoadAsync();

            // 详情页也显示"还剩几天"，它注册了这条消息会自己重查。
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
        if (_editingCard is null)
        {
            IsDatePanelVisible = false;
            return;
        }

        var card = _editingCard;
        IsDatePanelVisible = false;
        _editingCard = null;

        try
        {
            await _projects.SetTargetDateAsync(card.Id, null);
            await LoadAsync();
            WeakReferenceMessenger.Default.Send(new ItemsChangedMessage());
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 快捷选择：三天后 / 一周后 / 两周后 / 一个月后。
    ///
    /// 【为什么还要这几个按钮，日历不是点两下就行吗】
    /// 翻日历找"两周后的那一天"要点四五次、还要数格子；
    /// 而"两周内做完"恰恰是最常见的说法。
    /// 这几个按钮把最常用的几个答案摆在第一屏，日历留给"我心里有个具体日子"的时候。
    /// </summary>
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
    private void CancelDate()
    {
        IsDatePanelVisible = false;
        _editingCard = null;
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
