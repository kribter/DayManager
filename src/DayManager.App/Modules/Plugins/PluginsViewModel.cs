using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.App.Infrastructure;
using DayManager.App.Modules.Settings;
using DayManager.App.UI;
using DayManager.App.UI.Messages;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;

namespace DayManager.App.Modules.Plugins;

/// <summary>
/// 扩展管理页 ViewModel（单一真相源收口到后端 ApiClient.Plugins）：
/// 不再在前端双份扫描目录、双写 PluginStateStore/CredentialStore 或私自 new HttpClient。
/// </summary>
public sealed partial class PluginsViewModel : ObservableObject
{
    private readonly ThemeService _theme;
    private readonly ApiClient _api;
    private readonly BackendGuard _guard;
    private readonly AiSettings _aiSettings;

    public string LocalTrustNotice => PluginValidator.LocalTrustNotice;

    public ObservableCollection<PluginRowViewModel> Plugins { get; } = new();
    public ObservableCollection<PluginDraftRowViewModel> PendingDrafts { get; } = new();

    [ObservableProperty]
    public partial bool HasPendingDrafts { get; set; }

    [ObservableProperty]
    public partial bool HasPlugins { get; set; }

    [ObservableProperty]
    public partial bool HasNoPlugins { get; set; } = true;

    [ObservableProperty]
    public partial string ActiveThemeLabel { get; set; } = "当前主题：默认";

    [ObservableProperty]
    public partial string StatusBanner { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasStatusBanner { get; set; }

    public PluginsViewModel(ThemeService theme, ApiClient api, BackendGuard guard, AiSettings aiSettings)
    {
        _theme = theme;
        _api = api;
        _guard = guard;
        _aiSettings = aiSettings;
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        ActiveThemeLabel = string.IsNullOrWhiteSpace(_theme.ActiveThemePackId)
            ? "当前主题：默认"
            : $"当前主题包：{_theme.ActiveThemePackId}";

        var health = await _guard.EnsureAsync(s => SetBanner(s));
        if (!health.Ok)
        {
            SetBanner($"无法连接本地扩展宿主：{health.ErrorMessage}");
            return;
        }

        var list = await _api.GetPluginsAsync(reload: true);
        Plugins.Clear();
        if (list.Ok)
        {
            foreach (var p in list.Items)
            {
                Plugins.Add(new PluginRowViewModel
                {
                    Id = p.Id,
                    Name = p.Name,
                    Version = $"v{p.Version}",
                    TierLabel = p.Tier.ToUpperInvariant() switch
                    {
                        "L1" => "L1 工具",
                        "L2" => "L2 模块",
                        "L3" => "L3 主题",
                        _ => p.Tier
                    },
                    LocationLabel = string.Equals(p.RunLocation, "cloud", StringComparison.OrdinalIgnoreCase) ? "云端" : "本机",
                    PermissionsSummary = p.PermissionsSummary,
                    RequiresCredentials = p.RequiresCredentials,
                    IsEnabled = p.Enabled,
                    NeedsReapproval = p.NeedsReapproval,
                    StatusNote = p.StatusNote,
                    Manifest = p.Manifest,
                    DirectoryPath = p.DirectoryPath
                });
            }
        }
        else if (!string.IsNullOrWhiteSpace(list.Error))
        {
            SetBanner($"读取扩展列表失败：{list.Error}");
        }

        HasPlugins = Plugins.Count > 0;
        HasNoPlugins = !HasPlugins;
        await ScanExternalDraftsAsync();
    }

    [RelayCommand]
    private async Task GenerateDraftWithAiAsync()
    {
        var page = CurrentPage();
        if (page is null) return;

        var req = await page.DisplayPromptAsync(
            "AI 自写扩展",
            "用一句话描述你想做的扩展（如：做一个极简番茄钟 L2 模块，或写一个每日提醒工具）：",
            accept: "开始生成",
            cancel: "取消");
        if (string.IsNullOrWhiteSpace(req)) return;

        var health = await _guard.EnsureAsync(s => SetBanner(s));
        if (!health.Ok)
        {
            SetBanner($"后端未就绪：{health.ErrorMessage}");
            return;
        }

        SetBanner("正在调用强推理模型生成扩展草稿并自动校验试跑（最多自动自修 2 轮），请稍候…");
        var resolved = _aiSettings.ResolveForRole(AiModelRole.StrongReasoning);
        object? aiOverride = string.IsNullOrWhiteSpace(resolved.ApiKey)
            ? null
            : new { apiKey = resolved.ApiKey, baseUrl = resolved.BaseUrl, model = resolved.Model };

        var res = await _api.GeneratePluginDraftAsync(req.Trim(), aiOverride);
        await ScanExternalDraftsAsync();
        SetBanner(res.Ok
            ? $"{res.Message} 请在下方「待你审查」中预览或点击 [安装并启用]。"
            : $"草稿生成未通过校验：{res.Message}");
    }

    [RelayCommand]
    private async Task ScanExternalDraftsAsync()
    {
        var health = await _guard.EnsureAsync();
        if (!health.Ok) return;

        var drafts = await _api.GetPluginDraftsAsync();
        PendingDrafts.Clear();
        if (drafts.Ok)
        {
            foreach (var d in drafts.Items)
            {
                PendingDrafts.Add(new PluginDraftRowViewModel
                {
                    DraftId = d.DraftId,
                    Name = d.Manifest?.Name ?? d.DraftId,
                    ChannelLabel = d.SourceChannel == "ai_generated" ? "AI 生成草稿" : "外部 Agent 投放",
                    PermissionsSummary = d.PermissionsSummary,
                    StatusText = d.Valid ? "校验通过，待你审查" : $"校验未通过：{string.Join("；", d.Errors)}",
                    CodeSummary = d.CodeSummary,
                    DryRunOutput = d.DryRunOutput,
                    Valid = d.Valid,
                    DirectoryPath = d.DirectoryPath,
                    Manifest = d.Manifest
                });
            }
        }

        HasPendingDrafts = PendingDrafts.Count > 0;
    }

    [RelayCommand]
    private async Task PreviewDraftAsync(PluginDraftRowViewModel? draft)
    {
        var page = CurrentPage();
        if (page is null || draft?.Manifest is null) return;
        await page.Navigation.PushModalAsync(new PluginModulePage(draft.Manifest, draft.DirectoryPath, _api, _guard, isPreview: true));
    }

    [RelayCommand]
    private async Task ApproveDraftAsync(PluginDraftRowViewModel? draft)
    {
        var page = CurrentPage();
        if (page is null || draft is null || !draft.Valid) return;

        var ok = await page.DisplayAlertAsync(
            $"安装并启用「{draft.Name}」？",
            $"权限说明：\n{draft.PermissionsSummary}\n\n{PluginValidator.LocalTrustNotice}",
            "安装并启用",
            "取消");
        if (!ok) return;

        var res = await _api.ApprovePluginDraftAsync(draft.DraftId);
        SetBanner(res.Ok ? res.Message : $"安装草稿失败：{res.Message}");
        if (res.Ok)
        {
            WeakReferenceMessenger.Default.Send(new PluginsChangedMessage());
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DiscardDraftAsync(PluginDraftRowViewModel? draft)
    {
        if (draft is null) return;
        var res = await _api.DiscardPluginDraftAsync(draft.DraftId);
        SetBanner(res.Ok ? $"已放弃并清理草稿「{draft.Name}」。" : $"清理草稿失败：{res.Message}");
        await ScanExternalDraftsAsync();
    }

    [RelayCommand]
    private async Task OpenL2ModuleAsync(PluginRowViewModel? row)
    {
        var page = CurrentPage();
        if (page is null || row?.Manifest is null || !row.CanOpenL2) return;
        await page.Navigation.PushModalAsync(new PluginModulePage(row.Manifest, row.DirectoryPath, _api, _guard, isPreview: false));
    }

    [RelayCommand]
    private async Task InstallLocalPluginAsync()
    {
        var page = CurrentPage();
        if (page is null) return;

        var dir = await page.DisplayPromptAsync(
            "安装本地扩展",
            "输入本地扩展目录路径（包含 plugin.json 或 theme.json）：",
            accept: "审查权限",
            cancel: "取消");
        if (string.IsNullOrWhiteSpace(dir)) return;

        var check = await _api.ValidatePluginAsync(dir.Trim());
        if (!check.Ok || !check.Valid)
        {
            var errMsg = check.Errors.Count > 0 ? string.Join("\n", check.Errors) : check.Error ?? "校验失败";
            await page.DisplayAlertAsync("校验未通过", errMsg, "好");
            return;
        }

        var confirm = await page.DisplayAlertAsync(
            "确认安装该本地扩展？",
            $"权限说明：\n{check.PermissionsSummary}\n\n{PluginValidator.LocalTrustNotice}",
            "信任并启用",
            "取消");
        if (!confirm) return;

        var install = await _api.InstallLocalPluginAsync(dir.Trim());
        SetBanner(install.Ok ? install.Message : $"安装失败：{install.Message}");
        if (install.Ok)
        {
            WeakReferenceMessenger.Default.Send(new PluginsChangedMessage());
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task TogglePluginAsync(PluginRowViewModel? row)
    {
        if (row is null) return;
        var next = !row.IsEnabled;
        var approvePerms = false;

        if (next)
        {
            var page = CurrentPage();
            if (page is not null && row.NeedsReapproval)
            {
                var ok = await page.DisplayAlertAsync(
                    $"重新审查并启用「{row.Name}」？",
                    $"权限说明：\n{row.PermissionsSummary}\n\n{PluginValidator.LocalTrustNotice}",
                    "确认并开启",
                    "取消");
                if (!ok) return;
            }

            approvePerms = true;
        }

        var res = await _api.SetPluginEnabledAsync(row.Id, next, approvePerms);
        if (!res.Ok)
        {
            SetBanner($"操作失败：{res.Message}");
            return;
        }

        row.IsEnabled = next;
        WeakReferenceMessenger.Default.Send(new PluginsChangedMessage());
        SetBanner(next ? $"已开启「{row.Name}」。" : $"已停用「{row.Name}」（已从 AI 工具清单与侧栏移除）。");
        await LoadAsync();
    }

    [RelayCommand]
    private async Task ConfigurePluginAsync(PluginRowViewModel? row)
    {
        var page = CurrentPage();
        if (page is null || row is null) return;

        if (row.RequiresCredentials.Count == 0)
        {
            await page.DisplayAlertAsync($"{row.Name} · 权限说明", $"{row.PermissionsSummary}\n\n无需填写独立凭据。", "关闭");
            return;
        }

        var creds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in row.RequiresCredentials)
        {
            var val = await page.DisplayPromptAsync(
                $"{row.Name} · 独立凭据",
                $"填写 {key}（加密隔离存储，绝不进入聊天记录或提示词）：",
                accept: "保存",
                cancel: "跳过");
            if (!string.IsNullOrWhiteSpace(val))
            {
                creds[key] = val.Trim();
            }
        }

        if (creds.Count > 0)
        {
            var res = await _api.SavePluginCredentialsAsync(row.Id, creds);
            SetBanner(res.Ok ? $"已加密保存「{row.Name}」的 {creds.Count} 项独立凭据。" : $"保存凭据失败：{res.Message}");
        }
    }

    [RelayCommand]
    private async Task UninstallPluginAsync(PluginRowViewModel? row)
    {
        var page = CurrentPage();
        if (page is null || row is null) return;

        var ok = await page.DisplayAlertAsync("卸载扩展", $"确定彻底卸载「{row.Name}」（删除目录并清理独立凭据）吗？", "卸载", "取消");
        if (!ok) return;

        var res = await _api.UninstallPluginAsync(row.Id, deleteFiles: true);
        SetBanner(res.Ok ? $"已卸载「{row.Name}」。" : $"卸载失败：{res.Message}");
        if (res.Ok)
        {
            WeakReferenceMessenger.Default.Send(new PluginsChangedMessage());
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task SwitchThemePackAsync()
    {
        var page = CurrentPage();
        if (page is null) return;

        var packs = _theme.ListThemePacks();
        if (packs.Count == 0)
        {
            await page.DisplayAlertAsync("外观主题包", "themes/ 目录下暂无可用主题包。", "好");
            return;
        }

        var choices = packs.Select(p => $"{p.Name} ({p.Id})").ToArray();
        var picked = await page.DisplayActionSheetAsync("选择 L3 外观主题包", "取消", "还原默认主题", choices);
        if (string.IsNullOrEmpty(picked) || picked == "取消") return;

        if (picked == "还原默认主题")
        {
            await ResetThemeAsync();
            return;
        }

        var match = packs.FirstOrDefault(p => picked.EndsWith($"({p.Id})", StringComparison.Ordinal));
        if (match is not null)
        {
            var ok = await _theme.SetThemePackAsync(match.Id);
            ActiveThemeLabel = ok ? $"当前主题包：{match.Name}" : "当前主题：默认";
            SetBanner(ok ? $"已切换到主题包「{match.Name}」。" : "主题包校验失败，已自动回退默认主题。");
        }
    }

    [RelayCommand]
    private async Task ResetThemeAsync()
    {
        await _theme.ResetThemePackAsync();
        ActiveThemeLabel = "当前主题：默认";
        SetBanner("已还原默认外观主题。");
    }

    private void SetBanner(string text)
    {
        StatusBanner = text;
        HasStatusBanner = !string.IsNullOrWhiteSpace(text);
    }

    private static Page? CurrentPage() => Application.Current?.Windows.FirstOrDefault()?.Page;
}
