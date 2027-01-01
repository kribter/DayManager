using DayManager.Core.Common;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

internal sealed record RegisterRequest(string Username, string Password, string? DisplayName = null);
internal sealed record LoginRequest(string Username, string Password);

/// <summary>
/// 多用户账号鉴权端点（Phase 1 · WP6）：注册 / 登录 / 登出 / 当前账号查询。
/// </summary>
internal static class ProgramEndpointsAuth
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/register", async (
            RegisterRequest req,
            UserAccountRepository accounts,
            CancellationToken ct) =>
        {
            var res = await accounts.RegisterAsync(req.Username, req.Password, req.DisplayName, ct);
            if (!res.Ok || res.User is null)
            {
                return Results.BadRequest(new { ok = false, error = res.Error });
            }

            return Results.Ok(new
            {
                ok = true,
                userId = res.User.Id,
                username = res.User.Username,
                displayName = res.User.DisplayName,
                token = res.Token
            });
        });

        app.MapPost("/api/auth/login", async (
            LoginRequest req,
            UserAccountRepository accounts,
            CancellationToken ct) =>
        {
            var res = await accounts.LoginAsync(req.Username, req.Password, ct);
            if (!res.Ok || res.User is null)
            {
                return Results.Json(new { ok = false, error = res.Error }, statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new
            {
                ok = true,
                userId = res.User.Id,
                username = res.User.Username,
                displayName = res.User.DisplayName,
                token = res.Token
            });
        });

        app.MapPost("/api/auth/logout", async (
            HttpContext http,
            UserAccountRepository accounts,
            CancellationToken ct) =>
        {
            var bearer = ExtractBearer(http);
            var ok = await accounts.LogoutAsync(bearer, ct);
            return Results.Ok(new { ok });
        });

        app.MapGet("/api/auth/me", (HttpContext http) =>
        {
            var uid = UserContext.CurrentUserId;
            return Results.Ok(new
            {
                authenticated = true,
                mode = uid is null ? "local_default" : "multi_user",
                userId = uid
            });
        });
    }

    internal static string? ExtractBearer(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("Authorization", out var header) || header.Count == 0)
        {
            return null;
        }

        var raw = header[0] ?? string.Empty;
        const string prefix = "Bearer ";
        return raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? raw[prefix.Length..].Trim()
            : null;
    }
}
