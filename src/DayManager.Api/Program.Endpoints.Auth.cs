using DayManager.Core.Common;
using DayManager.Core.Modules.Settings;
using DayManager.Data.Modules.Settings;

namespace DayManager.Api;

internal sealed record RegisterRequest(string Username, string Password, string? DisplayName = null);
internal sealed record LoginRequest(string Username, string Password);

/// <summary>
/// 多用户账号鉴权端点（Phase 1 · WP6 + Phase 3 · P3-4 公网注册开关与 IP 频率限制）。
/// </summary>
public static class ProgramEndpointsAuth
{
    public static bool IsRegistrationAllowed(IConfiguration config)
    {
        var env = Environment.GetEnvironmentVariable("AUTH_ALLOW_REGISTER");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return !string.Equals(env.Trim(), "false", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(env.Trim(), "0", StringComparison.OrdinalIgnoreCase);
        }

        return config.GetValue("Auth:AllowRegister", true);
    }

    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/register", async (
            HttpContext http,
            RegisterRequest req,
            IConfiguration config,
            AuthRateLimiter rateLimiter,
            UserAccountRepository accounts,
            CancellationToken ct) =>
        {
            var ip = http.Connection.RemoteIpAddress?.ToString() ?? "local";
            if (!rateLimiter.TryAcquire($"reg:{ip}"))
            {
                return Results.Json(new { ok = false, error = "请求过于频繁，请稍后再试。" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (!IsRegistrationAllowed(config))
            {
                return Results.Json(new { ok = false, error = "服务端已关闭公开注册（AUTH_ALLOW_REGISTER=false）。" }, statusCode: StatusCodes.Status403Forbidden);
            }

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
            HttpContext http,
            LoginRequest req,
            AuthRateLimiter rateLimiter,
            UserAccountRepository accounts,
            CancellationToken ct) =>
        {
            var ip = http.Connection.RemoteIpAddress?.ToString() ?? "local";
            if (!rateLimiter.TryAcquire($"login:{ip}"))
            {
                return Results.Json(new { ok = false, error = "登录尝试过于频繁，请 5 分钟后再试。" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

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
