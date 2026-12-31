using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Data.Modules.Memory;

namespace DayManager.App.Modules.Memory;

/// <summary><see cref="IMemoryStore"/> 的本机 SQLite 实现，直接委托给 <see cref="MemoryRepository"/>。</summary>
public sealed class LocalMemoryStore(MemoryRepository memories) : IMemoryStore
{
    public Task<List<AiMemory>> GetAllAsync(CancellationToken ct = default) => memories.GetAllAsync(ct);
    public Task<AiMemory?> GetByIdAsync(Guid id, bool includeDeleted = false, CancellationToken ct = default) =>
        memories.GetByIdAsync(id, includeDeleted, ct);
    public Task<AiMemory> AddAsync(string content, string reason, MemorySubject subject = MemorySubject.You, CancellationToken ct = default) =>
        memories.AddAsync(content, reason, subject: subject, ct: ct);
    public Task<bool> UpdateAsync(Guid id, string content, string reason, MemorySubject? subject = null, CancellationToken ct = default) =>
        memories.UpdateAsync(id, content, reason, subject, ct);
    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default) => memories.DeleteAsync(id, ct);
}
