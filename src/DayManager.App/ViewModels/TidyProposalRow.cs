using CommunityToolkit.Mvvm.ComponentModel;

namespace DayManager.App.ViewModels;

/// <summary>
/// 「整理长标题」浮层里的一行：原标题 → AI 建议的「短标题 + 备注」，以及要不要采用。
///
/// 【为什么单独一个类，而不是直接绑 TitleTidyProposalDto】
/// 要显示"原标题"（DTO 里没有）、要能逐条切换"采用/跳过"、还要在切换后更新按钮上的字。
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

    public string ActionText => Adopt ? "采用" : "跳过";
}
