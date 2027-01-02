using CommunityToolkit.Mvvm.ComponentModel;
using DayManager.Core.Modules.Plugins;

namespace DayManager.App.Modules.Plugins;

/// <summary>扩展管理页的已安装扩展行视图模型。</summary>
public sealed partial class PluginRowViewModel : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string TierLabel { get; init; } = string.Empty;
    public string LocationLabel { get; init; } = string.Empty;
    public string PermissionsSummary { get; init; } = string.Empty;
    public List<string> RequiresCredentials { get; init; } = new();
    public bool NeedsReapproval { get; init; }
    public string? StatusNote { get; init; }
    public PluginManifest? Manifest { get; init; }
    public string DirectoryPath { get; init; } = string.Empty;
    public bool IsL2Module => string.Equals(Manifest?.Tier, "L2", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText), nameof(CanOpenL2))]
    public partial bool IsEnabled { get; set; }

    public string ToggleText => IsEnabled ? "已开启" : "已停用";
    public bool HasStatusNote => !string.IsNullOrWhiteSpace(StatusNote);
    public bool HasCredentials => RequiresCredentials.Count > 0;
    public bool CanOpenL2 => IsL2Module && IsEnabled;
}

/// <summary>Phase 4 · P4-3 待审查草稿行模型（来自 .drafts/ 或外部 .inbox/）。</summary>
public sealed class PluginDraftRowViewModel
{
    public string DraftId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ChannelLabel { get; init; } = string.Empty;
    public string PermissionsSummary { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public string CodeSummary { get; init; } = string.Empty;
    public string DryRunOutput { get; init; } = string.Empty;
    public bool HasCodeSummary => !string.IsNullOrWhiteSpace(CodeSummary);
    public bool HasDryRunOutput => !string.IsNullOrWhiteSpace(DryRunOutput);
    public bool Valid { get; init; }
    public string DirectoryPath { get; init; } = string.Empty;
    public PluginManifest? Manifest { get; init; }
    public bool IsL2 => string.Equals(Manifest?.Tier, "L2", StringComparison.OrdinalIgnoreCase);
}
