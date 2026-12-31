using DayManager.Core.Entities;
using DayManager.Data.Modules.Chat;

namespace DayManager.App.Modules.Chat;

/// <summary><see cref="IChatStore"/> 的本机 SQLite 实现，直接委托给 <see cref="ChatRepository"/>。</summary>
public sealed class LocalChatStore(ChatRepository chat) : IChatStore
{
    public Task<List<ChatMessage>> GetRecentAsync(int count, CancellationToken ct = default) => chat.GetRecentAsync(count, ct);
    public Task<int> CountAsync(CancellationToken ct = default) => chat.CountAsync(ct);
    public Task<ChatMessage> AddAsync(string role, string content, CancellationToken ct = default) =>
        chat.AddAsync(role, content, ct: ct);
    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => chat.DeleteAsync(id, ct);
    public Task<int> ClearAsync(CancellationToken ct = default) => chat.ClearAsync(ct);
}
