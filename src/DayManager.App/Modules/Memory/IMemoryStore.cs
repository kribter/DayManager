using DayManager.Core.Entities;
using DayManager.Core.Enums;

namespace DayManager.App.Modules.Memory;

/// <summary>
/// 界面对「记忆三主体」的窄接口（为后续远程同步 / 手机端解耦预留）。
/// </summary>
public interface IMemoryStore
{
    Task<List<AiMemory>> GetAllAsync(CancellationToken ct = default);
    Task<AiMemory?> GetByIdAsync(Guid id, bool includeDeleted = false, CancellationToken ct = default);
    Task<AiMemory> AddAsync(string content, string reason, MemorySubject subject = MemorySubject.You, CancellationToken ct = default);
    Task<bool> UpdateAsync(Guid id, string content, string reason, MemorySubject? subject = null, CancellationToken ct = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken ct = default);
}
