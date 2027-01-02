using DayManager.Api.Modules.Sync;
using DayManager.Core.Modules.Sync;

namespace DayManager.Api;

internal sealed record RegisterDeviceRequest(string DeviceId, string DeviceName, string Platform = "Windows");

/// <summary>
/// Phase 3 · P3-1 / P3-2 多用户增量同步与设备管理端点（/api/sync/*）。
/// </summary>
internal static class ProgramEndpointsSync
{
    public static void MapSyncEndpoints(this WebApplication app)
    {
        app.MapPost("/api/sync/pull", async (
            SyncPullRequest req,
            SyncGatewayService gateway,
            CancellationToken ct) =>
        {
            var res = await gateway.PullAsync(req, ct);
            return Results.Ok(res);
        });

        app.MapPost("/api/sync/push", async (
            SyncPushRequest req,
            SyncGatewayService gateway,
            CancellationToken ct) =>
        {
            var res = await gateway.PushAsync(req, ct);
            return Results.Ok(res);
        });

        app.MapGet("/api/sync/devices", async (
            SyncGatewayService gateway,
            CancellationToken ct) =>
        {
            var devices = await gateway.GetDevicesAsync(ct);
            return Results.Ok(new { count = devices.Count, devices });
        });

        app.MapPost("/api/sync/devices/register", async (
            RegisterDeviceRequest req,
            SyncGatewayService gateway,
            CancellationToken ct) =>
        {
            var devices = await gateway.RegisterDeviceAsync(req.DeviceId, req.DeviceName, req.Platform, ct);
            return Results.Ok(new { ok = true, devices });
        });
    }
}
