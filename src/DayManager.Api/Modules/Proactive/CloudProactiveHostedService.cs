using DayManager.Core.Modules.Proactive;
using DayManager.Data.Modules.Proactive;

namespace DayManager.Api.Modules.Proactive;

/// <summary>
/// Phase 3 · P3-3 云端 24h 主动巡检托管服务：
/// 仅当 DAYMANAGER_RUN_MODE=cloud 时启用（桌面本机模式立即返回，避免与 CompanionBackgroundService 重复触发）。
/// 每 60 秒运行一次 L1 扩展 0-token 预检钩子与到期约定扫描。
/// </summary>
public sealed class CloudProactiveHostedService : BackgroundService
{
    private readonly WakeupPipeline _pipeline;
    private readonly PromiseRepository _promises;
    private readonly ILogger<CloudProactiveHostedService> _logger;

    public CloudProactiveHostedService(
        WakeupPipeline pipeline,
        PromiseRepository promises,
        ILogger<CloudProactiveHostedService> logger)
    {
        _pipeline = pipeline;
        _promises = promises;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runMode = Environment.GetEnvironmentVariable("DAYMANAGER_RUN_MODE");
        if (!string.Equals(runMode, "cloud", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _logger.LogInformation("CloudProactiveHostedService 已启动（cloud 24h 巡检模式）。");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = DateTimeOffset.Now;
                await _pipeline.RunPrecheckHooksAsync(now, ct: stoppingToken);

                var active = await _promises.GetActiveAsync(stoppingToken);
                var due = new List<WakeupCandidate>();
                foreach (var p in active)
                {
                    if (p.DueAt is null || p.DueAt > now) continue;
                    if (p.LastTriggeredAt is { } last && (now - last) < TimeSpan.FromMinutes(30)) continue;

                    due.Add(new WakeupCandidate(
                        FactKey: $"promise:{p.Id}:{p.DueAt:yyyyMMddHHmm}",
                        Source: WakeupTriggerSource.ScheduledScan,
                        Urgency: p.Urgency,
                        Title: p.Content,
                        Detail: string.IsNullOrWhiteSpace(p.ActionRule) ? p.Content : p.ActionRule,
                        CreatedAt: now,
                        PromiseId: p.Id,
                        WhySource: "云端约定到期"));
                }

                if (due.Count > 0)
                {
                    await _pipeline.ProcessBatchAsync(due, now, ct: stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CloudProactiveHostedService 单轮巡检异常");
            }
        }
    }
}
