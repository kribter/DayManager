using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.App.Infrastructure;

namespace DayManager.App.Modules.Settings;

/// <summary>
/// 「整理长标题」浮层里的一行：原标题 → AI 建议的「短标题 + 备注」，以及要不要采用。
///
/// 【为什么单独一个类，而不是直接绑 TitleTidyProposalDto】
/// 要显示"原标题"（DTO 里没有）、要能逐条切换"要不要采用"、还要在切换后更新按钮上的字。
/// 一个带通知的小行对象最省事；DTO 只负责从后端搬数据。
/// </summary>
public partial class TidyProposalRow : ObservableObject
{
    public Guid Id { get; init; }

    /// <summary>改之前的标题（给用户对照）。</summary>
    public string OldTitle { get; init; } = string.Empty;

    /// <summary>AI 建议的新标题（≤ 20 字）。</summary>
    public string NewTitle { get; init; } = string.Empty;

    /// <summary>AI 建议的新备注（从原标题搬过来的细节）。</summary>
    public string? Notes { get; init; }

    public string NotesText => string.IsNullOrWhiteSpace(Notes) ? "（没有备注）" : Notes;

    /// <summary>要不要采用这条建议。默认采用——逐条看过、不同意的那条再点掉。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    public partial bool Adopt { get; set; } = true;

    /// <summary>
    /// 行尾按钮写的是「动作」，不是「当前状态」（2026-12-15 走查 #9 统一）：
    /// 默认全选（<see cref="Adopt"/> 为 true），所以按钮显示「跳过」——点它 = 不采用；
    /// 点掉之后按钮变成「采用」——点它 = 恢复采用。
    /// 如果按钮显示的是状态，用户会以为「采用」就是"已采用"，反而不敢点。
    /// </summary>
    public string ActionText => Adopt ? "跳过" : "采用";
}
