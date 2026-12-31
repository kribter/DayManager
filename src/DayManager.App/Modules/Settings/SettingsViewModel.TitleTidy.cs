using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Schedule;
using DayManager.Core.Modules.Schedule;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// SettingsViewModel 的一部分：整理长标题（2026-12-12 走查 #1，12-14 落地）。
///
/// 【这一块在做什么】
/// 20 字标题规则只管住了 AI 新生成的；以前存下来的、手动建的长标题没人管（真机上一条 32 字占三行）。
/// 这里做「存量清理」：扫出超过 20 字的标题 → 请后端让 AI 拆成「短标题 + 备注」→
/// **逐条列出、默认采用：行尾按钮显示动作（「跳过」= 不采用，「采用」= 恢复）→
/// 点「应用所选」才真的改库**。
///
/// 【为什么入口在设置页而不是日程页】
/// 这是一次性的清理工具，不是每天要点的东西；放日程页会占掉本来就紧的清单空间。
/// 改完回日程页时 MainPage.OnAppearing 会重查，立刻看到效果。
///
/// 【为什么不走 AI 的 actions / 撤销批次】
/// 它不是 AI 自作主张的改动，是用户逐条点头之后、客户端自己调仓储改的。
/// 因此也不占 action_log。改错了可以再改回来（标题和备注都在卡片编辑里）。
/// </summary>
public partial class SettingsViewModel
{
    public ObservableCollection<TidyProposalRow> TidyRows { get; } = new();

    /// <summary>确认浮层开没开。</summary>
    [ObservableProperty]
    public partial bool IsTidyTitlesOpen { get; set; }

    /// <summary>卡片上的一行状态（扫描中 / 没找到 / 失败原因 / 已整理几条）。</summary>
    [ObservableProperty]
    public partial string TidyStatusText { get; set; } = string.Empty;

    /// <summary>「应用所选（N 条）」。随勾选实时变。</summary>
    [ObservableProperty]
    public partial string TidyApplyText { get; set; } = "应用所选";

    /// <summary>正在扫或正在调 AI：按钮先禁用，防连点。 </summary>
    [ObservableProperty]
    public partial bool IsTidyBusy { get; set; }

    [RelayCommand]
    private async Task ScanLongTitlesAsync()
    {
        if (_items is null || IsTidyBusy)
        {
            return;
        }

        if (_api is null)
        {
            TidyStatusText = "没连上 AI 服务，整理不了。";
            return;
        }

        IsTidyBusy = true;

        try
        {
            TidyStatusText = "正在找超过 20 字的标题…";

            var longItems = await _items.GetLongTitleItemsAsync(TitleTidy.MaxTitleLength, TitleTidy.MaxBatch);

            if (longItems.Count == 0)
            {
                TidyStatusText = "没有超过 20 字的标题，不用整理。";
                return;
            }

            TidyStatusText = $"找到 {longItems.Count} 条超过 20 字的标题，正在请 AI 拆…";

            var result = await _api.TidyTitlesAsync(
                longItems.Select(x => (x.Id, x.Title, x.Notes)).ToList());

            if (!result.Ok)
            {
                TidyStatusText = "整理失败：" + (result.Error ?? "AI 没返回结果");
                return;
            }

            if (result.Proposals.Count == 0)
            {
                TidyStatusText = $"找到 {longItems.Count} 条，但 AI 没给出能用的建议（可能拆不开，或会丢信息）。";
                return;
            }

            TidyRows.Clear();

            foreach (var p in result.Proposals)
            {
                var old = longItems.FirstOrDefault(x => x.Id == p.Id);
                if (old is null)
                {
                    continue;
                }

                TidyRows.Add(new TidyProposalRow
                {
                    Id = p.Id,
                    OldTitle = old.Title,
                    NewTitle = p.Title,
                    Notes = p.Notes
                });
            }

            if (TidyRows.Count == 0)
            {
                TidyStatusText = "AI 的建议都对不上原来的记录，没整理成。";
                return;
            }

            IsTidyTitlesOpen = true;
            TidyStatusText = $"AI 给了 {TidyRows.Count} 条建议，逐条看一下再点「应用所选」。";
            UpdateTidyApplyText();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("扫描长标题", ex);
            TidyStatusText = "整理失败：" + ex.Message;
        }
        finally
        {
            IsTidyBusy = false;
        }
    }

    /// <summary>浮层里点一行上的「跳过 / 采用」（按钮显示的是动作：默认全选所以显示「跳过」）。</summary>
    [RelayCommand]
    private void ToggleTidyRow(TidyProposalRow row)
    {
        if (row is null)
        {
            return;
        }

        row.Adopt = !row.Adopt;
        UpdateTidyApplyText();
    }

    /// <summary>关掉浮层：一条都不改。</summary>
    [RelayCommand]
    private void CloseTidyTitles()
    {
        if (TidyRows.Count > 0)
        {
            TidyStatusText = "没改任何一条。";
        }

        IsTidyTitlesOpen = false;
        TidyRows.Clear();
        UpdateTidyApplyText();
    }

    /// <summary>应用勾选的那些：逐条写回标题 + 备注。</summary>
    [RelayCommand]
    private async Task ApplyTidyTitlesAsync()
    {
        if (_items is null)
        {
            return;
        }

        var adopted = TidyRows.Where(x => x.Adopt).ToList();

        if (adopted.Count == 0)
        {
            TidyStatusText = "一条都没选，没改。";
            CloseTidyTitles();
            return;
        }

        try
        {
            var done = 0;

            foreach (var row in adopted)
            {
                var updated = await _items.UpdateTitleAndNotesAsync(row.Id, row.NewTitle, row.Notes);
                if (updated is not null)
                {
                    done++;
                }
            }

            IsTidyTitlesOpen = false;
            TidyRows.Clear();
            TidyStatusText = $"已整理 {done} 条。还剩的长标题可以再扫一次。";
            UpdateTidyApplyText();
        }
        catch (Exception ex)
        {
            CrashLogger.Write("应用长标题整理", ex);
            TidyStatusText = "改到一半失败了：" + ex.Message;
        }
    }

    private void UpdateTidyApplyText() =>
        TidyApplyText = $"应用所选（{TidyRows.Count(x => x.Adopt)} 条）";
}
