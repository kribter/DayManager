namespace DayManager.App.Infrastructure;

/// <summary>
/// 客户端调用后端 AI / 记忆 / 撤销能力的抽象接口（为后续可测试性、离线降级或远程后端切换预留）。
/// </summary>
public interface IAiBackendClient
{
    Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken = default);
    Task<AgentTurn> AgentAsync(
        IReadOnlyList<ChatMessageDto> messages,
        DateOnly? today = null,
        byte[]? imageBytes = null,
        string imageMime = "image/png",
        CancellationToken cancellationToken = default);
    Task<UndoOutcome> UndoAsync(Guid batchId, bool force = false, CancellationToken cancellationToken = default);
    Task<string?> RefreshMemorySummaryAsync(CancellationToken cancellationToken = default);
    Task<bool> DistillMemoriesAsync(int days = 7, CancellationToken cancellationToken = default);
    Task<TitleTidyResult> TidyTitlesAsync(
        IReadOnlyList<(Guid Id, string Title, string? Notes)> items,
        CancellationToken cancellationToken = default);
    Task<string?> ExtractTextAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default);
}
