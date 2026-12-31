using DayManager.Core.Entities;

namespace DayManager.App.Modules.Chat;

/// <summary>
/// 界面对「对话历史」的窄接口（为后续多端同步 / 云端历史预留）。
/// </summary>
public interface IChatStore
{
    Task<List<ChatMessage>> GetRecentAsync(int count, CancellationToken ct = default);
    Task<int> CountAsync(CancellationToken ct = default);
    Task<ChatMessage> AddAsync(string role, string content, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
    Task<int> ClearAsync(CancellationToken ct = default);
}
