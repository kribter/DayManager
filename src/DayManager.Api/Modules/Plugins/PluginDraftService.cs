using System.Text.Json;
using DayManager.Api.Models;
using DayManager.Api.Modules.Chat;
using DayManager.Core.Modules.Chat;
using DayManager.Core.Modules.Plugins;

namespace DayManager.Api.Modules.Plugins;

/// <summary>待人类审查的草稿项（来自软件内 AI 生成 .drafts/ 或外部编程 Agent 投放 .inbox/）。</summary>
public sealed record PluginDraftReviewItem(
    string DraftId,
    string SourceChannel, // "ai_generated" | "external_inbox"
    string DirectoryPath,
    PluginManifest? Manifest,
    bool Valid,
    string PermissionsSummary,
    string DryRunOutput,
    List<string> Errors,
    string CodeSummary);

/// <summary>AI 自写扩展结果（含最多 2 轮自动修复计数）。</summary>
public sealed record AiDraftGenerationResult(
    bool Ok,
    PluginDraftReviewItem? Draft,
    int RepairRoundsUsed,
    string? Error = null);

/// <summary>
/// Phase 4 · P4-3 双通道写扩展草稿与审查服务：
/// - 通道 A：软件内 AI（走强推理模型）生成 L1/L2/L3 草稿落盘至 plugins/.drafts/&lt;id&gt;/，自动校验试跑并支持 1–2 轮自修；
/// - 通道 B：外部编程 Agent 投放至 plugins/.inbox/&lt;id&gt;/，扫描并走同一套校验试跑；
/// - 硬规则：未人工点击 [安装并启用] 前，草稿绝不进入正式 plugins/、ToolRegistry 或侧栏。
/// </summary>
public sealed class PluginDraftService
{
    public const int MaxSelfRepairRounds = 2;

    private readonly PluginHostService _host;
    private readonly AiProxy _proxy;
    private readonly ILogger<PluginDraftService> _logger;

    public PluginDraftService(
        PluginHostService host,
        AiProxy proxy,
        ILogger<PluginDraftService> logger)
    {
        _host = host;
        _proxy = proxy;
        _logger = logger;
    }

    public string DraftsRoot => Path.Combine(_host.PluginsRoot, ".drafts");
    public string InboxRoot => Path.Combine(_host.PluginsRoot, ".inbox");

    /// <summary>扫描 .drafts/ 与 .inbox/，统一跑校验与隔离试跑，返回「待你审查」队列。</summary>
    public async Task<List<PluginDraftReviewItem>> ScanPendingDraftsAsync(CancellationToken ct = default)
    {
        var results = new List<PluginDraftReviewItem>();
        await ScanFolderAsync(DraftsRoot, "ai_generated", results, ct);
        await ScanFolderAsync(InboxRoot, "external_inbox", results, ct);
        return results;
    }

    /// <summary>通道 A：由强推理模型生成符合 PLUGIN_SPEC 的扩展草稿并自动校验/自修最多 2 轮。</summary>
    public async Task<AiDraftGenerationResult> GenerateDraftWithAiAsync(
        string userRequirement,
        AiOverride? reasoningAi = null,
        Func<string, CancellationToken, Task<string?>>? customInvoker = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userRequirement))
        {
            return new AiDraftGenerationResult(false, null, 0, "请先描述你想做的扩展功能。");
        }

        Directory.CreateDirectory(DraftsRoot);
        var prompt = BuildGenerationPrompt(userRequirement, previousErrors: null);
        PluginDraftReviewItem? lastReview = null;
        var repairs = 0;

        for (var attempt = 0; attempt <= MaxSelfRepairRounds; attempt++)
        {
            if (attempt > 0) repairs++;

            string? rawOutput;
            if (customInvoker is not null)
            {
                rawOutput = await customInvoker(prompt, ct);
            }
            else
            {
                var req = new ChatRequest
                {
                    Messages = new List<ChatMessage> { new() { Role = "system", Content = prompt } },
                    JsonMode = true,
                    MaxTokens = 2400,
                    Ai = reasoningAi,
                    ModelRole = "reasoning"
                };
                var resp = await _proxy.ChatAsync(req, ct);
                rawOutput = resp.Success ? AiProxy.ExtractContent(resp.Body) : null;
            }

            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return new AiDraftGenerationResult(false, lastReview, repairs, "强推理模型未返回有效扩展草稿，请检查模型配置后重试。");
            }

            var (writtenDir, draftId, parseErr) = WriteGeneratedBundleToDrafts(rawOutput);
            if (parseErr is not null || writtenDir is null || draftId is null)
            {
                prompt = BuildGenerationPrompt(userRequirement, new List<string> { parseErr ?? "输出 JSON 缺少 files 映射。" });
                continue;
            }

            lastReview = await ValidateSingleDraftAsync(writtenDir, draftId, "ai_generated", ct);
            if (lastReview.Valid)
            {
                return new AiDraftGenerationResult(true, lastReview, repairs);
            }

            prompt = BuildGenerationPrompt(userRequirement, lastReview.Errors);
        }

        return new AiDraftGenerationResult(
            false,
            lastReview,
            repairs,
            lastReview is null
                ? "扩展草稿生成失败。"
                : $"自动自修 {repairs} 轮后校验仍未通过：{string.Join("；", lastReview.Errors)}");
    }

    /// <summary>人类明确点击 [安装并启用]：将通过校验的草稿从 .drafts/.inbox 迁入正式 plugins/ 并热挂载。</summary>
    public async Task<(bool Ok, string Message)> ApproveAndInstallDraftAsync(string draftId, CancellationToken ct = default)
    {
        var sourceDir = FindDraftDir(draftId);
        if (sourceDir is null)
        {
            return (false, $"找不到草稿：{draftId}");
        }

        var check = await _host.ValidateDirectoryAsync(sourceDir, ct);
        if (!check.Valid)
        {
            return (false, $"草稿未通过校验，拒绝安装：{string.Join("；", check.Errors)}");
        }

        var manifestPath = Path.Combine(sourceDir, "plugin.json");
        if (!File.Exists(manifestPath))
        {
            // Phase 4 · P4-3：L3 theme.json 主题包草稿安装进 themes/<id>/
            var themePath = Path.Combine(sourceDir, "theme.json");
            if (File.Exists(themePath))
            {
                var themeCheck = ThemePackValidator.ValidateJson(await File.ReadAllTextAsync(themePath, ct));
                if (!themeCheck.Valid || themeCheck.Pack is null)
                {
                    return (false, $"主题包草稿校验未通过：{string.Join("；", themeCheck.Errors)}");
                }

                var themesRoot = DayManager.Core.Common.AppPaths.ResolveRoot("themes");
                var themeTarget = Path.Combine(themesRoot, themeCheck.Pack.Id);
                if (Directory.Exists(themeTarget))
                {
                    Directory.Delete(themeTarget, recursive: true);
                }

                DayManager.Core.Common.AppPaths.CopyDirectory(sourceDir, themeTarget);
                Directory.Delete(sourceDir, recursive: true);
                return (true, $"已安装 L3 主题包「{themeCheck.Pack.Name}」，可在「切换主题包」中启用。");
            }

            return (false, "草稿缺少 plugin.json 或 theme.json。");
        }

        var manifestJson = await File.ReadAllTextAsync(manifestPath, ct);
        var manifest = PluginValidator.ValidateJson(manifestJson).Manifest!;
        var targetDir = Path.Combine(_host.PluginsRoot, manifest.Id);
        if (Directory.Exists(targetDir))
        {
            Directory.Delete(targetDir, recursive: true);
        }

        DayManager.Core.Common.AppPaths.CopyDirectory(sourceDir, targetDir);
        Directory.Delete(sourceDir, recursive: true);

        await _host.ReloadAsync(ct);
        await _host.SetEnabledAsync(manifest.Id, true, approvePermissions: true, ct);
        return (true, $"已安装并启用扩展「{manifest.Name}」。");
    }

    /// <summary>人类点击 [放弃]：彻底清理草稿目录。</summary>
    public bool DiscardDraft(string draftId)
    {
        var sourceDir = FindDraftDir(draftId);
        if (sourceDir is null || !Directory.Exists(sourceDir))
        {
            return false;
        }

        Directory.Delete(sourceDir, recursive: true);
        return true;
    }

    private async Task ScanFolderAsync(string root, string channel, List<PluginDraftReviewItem> results, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in Directory.GetDirectories(root))
        {
            var id = Path.GetFileName(dir);
            results.Add(await ValidateSingleDraftAsync(dir, id, channel, ct));
        }
    }

    private async Task<PluginDraftReviewItem> ValidateSingleDraftAsync(string dir, string draftId, string channel, CancellationToken ct)
    {
        var val = await _host.ValidateDirectoryAsync(dir, ct);
        PluginManifest? manifest = null;
        var manifestPath = Path.Combine(dir, "plugin.json");
        if (File.Exists(manifestPath))
        {
            manifest = PluginValidator.ValidateJson(await File.ReadAllTextAsync(manifestPath, ct)).Manifest;
        }
        else
        {
            var themePath = Path.Combine(dir, "theme.json");
            if (File.Exists(themePath))
            {
                var tp = ThemePackValidator.ValidateJson(await File.ReadAllTextAsync(themePath, ct)).Pack;
                if (tp is not null)
                {
                    manifest = new PluginManifest
                    {
                        Id = tp.Id,
                        Name = tp.Name,
                        Version = tp.Version,
                        Tier = "L3",
                        RunLocation = "local",
                        Permissions = new PluginPermissions()
                    };
                }
            }
        }

        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var summary = $"包含 {files.Count} 个文件：{string.Join("、", files.Take(6))}";

        return new PluginDraftReviewItem(
            DraftId: manifest?.Id ?? draftId,
            SourceChannel: channel,
            DirectoryPath: dir,
            Manifest: manifest,
            Valid: val.Valid,
            PermissionsSummary: val.PermissionsSummary,
            DryRunOutput: val.DryRunOutput,
            Errors: val.Errors,
            CodeSummary: summary);
    }

    private (string? Dir, string? Id, string? Error) WriteGeneratedBundleToDrafts(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                return (null, null, "生成结果缺少 id。");
            }

            if (!root.TryGetProperty("files", out var filesElem) || filesElem.ValueKind != JsonValueKind.Object)
            {
                return (null, null, "生成结果缺少 files 对象。");
            }

            var safeId = string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_')).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(safeId) || !PluginValidator.IdRegex.IsMatch(safeId))
            {
                return (null, null, $"生成结果的 id 不合法：{id}");
            }

            var draftsFull = Path.GetFullPath(DraftsRoot);
            var targetDir = Path.GetFullPath(Path.Combine(draftsFull, safeId));
            if (!targetDir.StartsWith(draftsFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return (null, null, $"生成目标路径越界：{safeId}");
            }

            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
            Directory.CreateDirectory(targetDir);

            foreach (var prop in filesElem.EnumerateObject())
            {
                var rel = prop.Name.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                if (rel.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
                {
                    return (null, null, $"检测到非法相对路径：{prop.Name}");
                }

                var full = Path.GetFullPath(Path.Combine(targetDir, rel));
                if (!full.StartsWith(targetDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, null, $"检测到越界文件路径：{prop.Name}");
                }

                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.WriteAllText(full, prop.Value.GetString() ?? string.Empty);
            }

            return (targetDir, safeId, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "解析 AI 生成扩展草稿失败");
            return (null, null, $"JSON 解析失败：{ex.Message}");
        }
    }

    /// <summary>按草稿 ID 读取 .drafts/.inbox 中对应草稿的合法清单（供 L2 预览权限校验使用）。</summary>
    public PluginManifest? FindDraftManifest(string draftId)
    {
        var dir = FindDraftDir(draftId);
        if (dir is null) return null;
        var manifestPath = Path.Combine(dir, "plugin.json");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            return PluginValidator.ValidateJson(File.ReadAllText(manifestPath)).Manifest;
        }
        catch
        {
            return null;
        }
    }

    private string? FindDraftDir(string draftId)
    {
        if (string.IsNullOrWhiteSpace(draftId) || !PluginValidator.IdRegex.IsMatch(draftId.Trim()))
        {
            return null;
        }

        var cleanId = draftId.Trim();
        foreach (var root in new[] { DraftsRoot, InboxRoot })
        {
            var rootFull = Path.GetFullPath(root);
            var direct = Path.GetFullPath(Path.Combine(rootFull, cleanId));
            if (direct.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(direct))
            {
                return direct;
            }
        }

        return null;
    }

    private static string BuildGenerationPrompt(string requirement, List<string>? previousErrors)
    {
        var errPart = previousErrors is { Count: > 0 }
            ? $"\n【上一轮校验/试跑失败，请针对以下错误修复】\n- {string.Join("\n- ", previousErrors)}\n"
            : string.Empty;

        return "你是 DayManager 扩展生成助手，请严格按 PLUGIN_SPEC v1 输出单个 JSON 对象："
            + "{\"id\":\"<lowercase-id>\",\"files\":{\"plugin.json\":\"...\",\"main.py 或 ui/index.html\":\"...\"}}\n"
            + "要求：必须声明最小权限 permissions；严禁触及 L4 安全底线（改人设/权限/action_logs）；L1 脚本需支持 dry_run 自检。\n"
            + $"用户需求：{requirement}{errPart}";
    }
}
