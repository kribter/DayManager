using DayManager.Api.Modules.Plugins;
using DayManager.Core.Modules.Plugins;

namespace DayManager.Api;

internal sealed record ValidatePluginRequest(string DirectoryPath);
internal sealed record SetPluginEnabledRequest(bool Enabled, bool ApprovePermissions = false);
internal sealed record SavePluginCredentialsRequest(Dictionary<string, string> Credentials);
internal sealed record GenerateDraftRequest(string Requirement, DayManager.Api.Models.AiOverride? Ai = null);

/// <summary>
/// Phase 2 · P2-1 / P2-5 扩展宿主管理与校验试跑端点（/api/plugins/*）。
/// </summary>
internal static class ProgramEndpointsPlugins
{
    private static bool IsPublicPluginMgmtBlocked() =>
        string.Equals(Environment.GetEnvironmentVariable("DAYMANAGER_PUBLIC_MODE"), "true", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Environment.GetEnvironmentVariable("DAYMANAGER_ALLOW_PUBLIC_PLUGINS"), "true", StringComparison.OrdinalIgnoreCase);

    public static void MapPluginEndpoints(this WebApplication app)
    {
        app.MapGet("/api/plugins", async (
            PluginHostService host,
            bool? reload,
            CancellationToken ct) =>
        {
            if (reload == true)
            {
                await host.ReloadAsync(ct);
            }

            var items = host.GetAll().Select(p => new
            {
                id = p.Manifest.Id,
                name = p.Manifest.Name,
                version = p.Manifest.Version,
                tier = p.Manifest.Tier,
                runtime = p.Manifest.Runtime,
                runLocation = p.Manifest.RunLocation,
                enabled = p.Enabled,
                needsReapproval = p.NeedsReapproval,
                statusNote = p.StatusNote,
                permissionsSummary = p.PermissionsSummary,
                directoryPath = p.DirectoryPath,
                manifest = p.Manifest,
                requiresCredentials = p.Manifest.Permissions?.RequiresCredentials ?? new List<string>(),
                tools = p.Manifest.Tools.Select(t => new { t.Name, t.Description, t.Access })
            });

            return Results.Ok(new
            {
                trustNotice = PluginValidator.LocalTrustNotice,
                pluginsRoot = host.PluginsRoot,
                items
            });
        });

        app.MapPost("/api/plugins/validate", async (
            ValidatePluginRequest req,
            PluginHostService host,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器本地扩展校验管理接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var res = await host.ValidateDirectoryAsync(req.DirectoryPath, ct);
            return Results.Ok(new
            {
                valid = res.Valid,
                permissions_summary = res.PermissionsSummary,
                dry_run_output = res.DryRunOutput,
                errors = res.Errors
            });
        });

        app.MapPost("/api/plugins/install", async (
            ValidatePluginRequest req,
            PluginHostService host,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器本地扩展安装管理接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var (ok, message, plugin) = await host.InstallLocalDirectoryAsync(req.DirectoryPath, ct);
            return ok
                ? Results.Ok(new { ok = true, message, id = plugin?.Manifest.Id })
                : Results.BadRequest(new { ok = false, error = message });
        });

        app.MapPost("/api/plugins/{id}/enable", async (
            string id,
            SetPluginEnabledRequest req,
            PluginHostService host,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用全局扩展启停管理接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var ok = await host.SetEnabledAsync(id, req.Enabled, req.ApprovePermissions, ct);
            return ok
                ? Results.Ok(new { ok = true, id, enabled = req.Enabled })
                : Results.NotFound(new { error = $"找不到扩展：{id}" });
        });

        app.MapPost("/api/plugins/{id}/credentials", async (
            string id,
            SavePluginCredentialsRequest req,
            PluginHostService host,
            CancellationToken ct) =>
        {
            if (req.Credentials is null || req.Credentials.Count == 0)
            {
                return Results.BadRequest(new { error = "凭据内容不能为空" });
            }

            await host.SaveCredentialsAsync(id, req.Credentials, ct);
            // 凭据绝不回显、绝不写普通日志
            return Results.Ok(new { ok = true, id, savedKeys = req.Credentials.Keys.ToList() });
        });

        app.MapDelete("/api/plugins/{id}", async (
            string id,
            bool? deleteFiles,
            PluginHostService host,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用全局扩展卸载管理接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var ok = await host.UninstallAsync(id, deleteFiles == true, ct);
            return ok
                ? Results.Ok(new { ok = true, id })
                : Results.NotFound(new { error = $"找不到扩展：{id}" });
        });

        // Phase 4 · P4-1：L2 WebView JSON-RPC 2.0 Bridge 端点（支持 isPreview 只读预览拦截）
        app.MapPost("/api/plugins/{id}/bridge", async (
            string id,
            bool? isPreview,
            L2BridgeRequest req,
            PluginHostService host,
            PluginDraftService drafts,
            L2BridgeDispatcher dispatcher,
            CancellationToken ct) =>
        {
            PluginPermissions? previewPerms = null;
            if (isPreview == true && host.Find(id) is null)
            {
                previewPerms = drafts.FindDraftManifest(id)?.Permissions;
            }

            var res = await dispatcher.DispatchAsync(
                id,
                req,
                isPreviewMode: isPreview == true,
                previewPermissionsOverride: previewPerms,
                ct: ct);
            return Results.Ok(res);
        });

        // Phase 4 · P4-3：双通道草稿队列（.drafts/ + .inbox/）
        app.MapGet("/api/plugins/drafts", async (
            PluginDraftService drafts,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器草稿扫描接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var items = await drafts.ScanPendingDraftsAsync(ct);
            return Results.Ok(new
            {
                trustNotice = PluginValidator.LocalTrustNotice,
                inboxRoot = drafts.InboxRoot,
                count = items.Count,
                items
            });
        });

        app.MapPost("/api/plugins/drafts/generate", async (
            GenerateDraftRequest req,
            PluginDraftService drafts,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器端生成草稿接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var res = await drafts.GenerateDraftWithAiAsync(req.Requirement, req.Ai, ct: ct);
            return Results.Ok(res);
        });

        app.MapPost("/api/plugins/drafts/{id}/approve", async (
            string id,
            PluginDraftService drafts,
            CancellationToken ct) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器端安装草稿接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var (ok, msg) = await drafts.ApproveAndInstallDraftAsync(id, ct);
            return ok ? Results.Ok(new { ok = true, message = msg }) : Results.BadRequest(new { ok = false, error = msg });
        });

        app.MapDelete("/api/plugins/drafts/{id}", (
            string id,
            PluginDraftService drafts) =>
        {
            if (IsPublicPluginMgmtBlocked())
            {
                return Results.Json(new { error = "公网多用户模式下默认禁用服务器端删除草稿接口" }, statusCode: StatusCodes.Status403Forbidden);
            }

            var ok = drafts.DiscardDraft(id);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = $"找不到草稿：{id}" });
        });
    }
}
