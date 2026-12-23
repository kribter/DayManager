using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Messages;
using DayManager.App.Services;
using DayManager.Core.Enums;
using DayManager.Core.Planning;
using DayManager.Data.Repositories;

namespace DayManager.App.ViewModels;

/// <summary>
/// MainViewModel 的一部分（「先做 10 分钟」（可同时开多条）以及杂项辅助）。
///
/// 【为什么拆】2026-12-02：这些 ViewModel 都上千行了，
/// 改一处要先把整个文件读一遍。分部类不改调用点，只换文件位置。
/// </summary>
public partial class MainViewModel
{
    // ================= 「先做 10 分钟」（可同时开多条） =================

    /// <summary>正在进行的会话集合，界面第 2 行逐条显示（2026-12-23 接回计时）。</summary>
    public ObservableCollection<FocusSession> FocusSessions => _focus?.Sessions ?? _noFocusSessions;

    private static readonly ObservableCollection<FocusSession> _noFocusSessions = new();

    /// <summary>点条目上的「10 分钟」。同一任务再点一下 = 到点收尾（FocusSessionService 里判）。</summary>
    [RelayCommand]
    private async Task StartFocusAsync(ItemViewModel item)
    {
        if (_focus is null)
        {
            return;
        }

        try
        {
            var updated = await _focus.StartAsync(item.Id, item.Title);

            if (updated is not null)
            {
                // 刷新这一行：状态刚被改成"进行中"（或从暂停继续），徽章和副标题都要跟着变。
                item.Update(updated);
                UpdateSummary();
            }
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>到点后的「再来 10 分钟」。</summary>
    [RelayCommand]
    private void ContinueFocus(FocusSession session)
    {
        _focus?.Continue(session);
    }

    /// <summary>计时中的「停」/ 到点后的「今天先到这」：暂停任务、收掉这轮，刷新列表。</summary>
    [RelayCommand]
    private async Task EndFocusAsync(FocusSession session)
    {
        if (_focus is null)
        {
            return;
        }

        try
        {
            await _focus.EndAsync(session);
            await LoadAsync();

            // 【停在哪：这时候问最有价值】
            // 刚做完一轮 10 分钟、脑子还在这件事里，"停在哪里"一句话就能写出来；
            // 等晚上再问，他只能回一句"写了一些"。而且是可选的——跳过不影响任何东西。
            await PromptProgressAsync(session.ItemId, session.ItemTitle);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>
    /// 问一句「停在哪」并存下来。可跳过（直接取消 / 留空都行）。
    ///
    /// 【为什么用一句话输入，不做位置选择器】位置是自由的（"第三节第一段""第 4 题"），
    /// 任何预置选项都覆盖不了；输一句话的成本比翻选项低。
    /// </summary>
    private async Task PromptProgressAsync(Guid itemId, string itemTitle)
    {
        var page = Application.Current is { Windows.Count: > 0 } app ? app.Windows[0].Page : null;

        if (page is null)
        {
            return;
        }

        var note = await page.DisplayPromptAsync(
            "停在哪？",
            $"「{itemTitle}」推进到哪了？一句位置就行（第三节第一段 / 第 4 题）。不写也没事。",
            accept: "记下",
            cancel: "跳过",
            maxLength: 200);

        if (string.IsNullOrWhiteSpace(note))
        {
            return;
        }

        try
        {
            await _itemRepository.SetProgressNoteAsync(itemId, note.Trim());
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    /// <summary>卡片上的垃圾桶：确认后软删除这条。</summary>
    [RelayCommand]
    private async Task DeleteItemAsync(ItemViewModel item)
    {
        try
        {
            await _actions.DeleteAsync(item, LoadAsync);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(ex);
        }
    }

    private async Task ChangeStatusAsync(ItemViewModel item, ItemStatus status)
    {
        var updated = await _itemRepository.SetStatusAsync(item.Id, status);
        if (updated is not null)
        {
            item.Update(updated);
            UpdateSummary();
        }
    }

    // ================= 辅助 =================

    /// <summary>
    /// 刷新顶部的完成统计。
    ///
    /// 【为什么完成数不用查数据库】
    /// 列表已经在内存里了，直接数一遍比再查一次库更快也更简单。
    /// 只有"虚假的优化"才会坚持用 SQL 的 COUNT 去取一个明明就在眼前的数字。
    /// </summary>
    private void UpdateSummary()
    {
        // 分母是「今天一共安排了几件」= 还没做的 + 已经做完的。
        // 【这一行不能只数 TodayItems】把它们分成两段之后，
        // 只数主清单会让分母随着完成而缩小，全做完时变成 0/0——
        // 明明干了一整天，顶上的进度条反而归零。分组最容易踩的就是这个坑。
        var total = TodayItems.Count + DoneItems.Count;
        var done = DoneItems.Count;

        // 除零保护：清单为空时不能让进度条炸掉，也不能显示 NaN%
        CompletionRatio = total == 0 ? 0 : (double)done / total;

        SummaryText = total == 0
            ? (IsViewingToday ? "今天还没有安排" : "这一天还没有安排")
            : $"已完成 {done} / {total} 件"
              // 把"这一天总共要花多久"一并说出来：这是决定"今天能不能开始"的第一信息，
              // 而它原本要用户自己在心里把每行的估时加起来。
              + TotalEstimateText();
    }

    /// <summary>
    /// 清单里所有任务估时的合计。没有估过时的任务不参与，所以可能为空串。
    ///
    /// 只合计「还没做的」：这句话回答的是"今天还要花多久"，
    /// 已经做完的那几件算进去只会让剩余负担看起来比实际重。
    /// </summary>
    private string TotalEstimateText()
    {
        var minutes = TodayItems.Sum(x => x.Item.EstimateMinutes ?? 0);
        return minutes > 0 ? $"，合计 {DurationText.Format(minutes)}" : string.Empty;
    }

    /// <summary>
    /// 当前显示的页面。弹窗类操作必须从页面对象上发起。
    ///
    /// 【为什么不直接用 Application.Current.MainPage】
    /// 那是早期 Xamarin.Forms 的写法，MAUI 推荐从 Windows 集合取，
    /// 因为现在支持多窗口（同一个 App 可以同时开好几个窗口）。
    /// </summary>
    private static Page? CurrentPage =>
        Application.Current?.Windows.Count > 0 ? Application.Current.Windows[0].Page : null;

    /// <summary>
    /// 统一处理异常。
    ///
    /// 【为什么每个命令都要 try-catch】
    /// 数据库操作在真机上随时可能失败：文件被占用、磁盘满、权限被系统回收……
    /// 不捕获的话就是直接崩溃，用户只看到一个闪退，
    /// 你连哪里出错都不知道。显示出来至少能立刻知道原因。
    /// </summary>
    private static async Task ReportErrorAsync(Exception ex)
    {
        var page = CurrentPage;
        if (page is not null)
        {
            await page.DisplayAlertAsync("出错了", ex.Message, "好");
        }
    }
}
