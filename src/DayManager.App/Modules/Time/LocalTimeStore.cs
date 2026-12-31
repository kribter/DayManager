using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Time;
using DayManager.Data.Modules.Time;

namespace DayManager.App.Modules.Time;

/// <summary><see cref="ITimeStore"/> 的本机 SQLite 实现，组合 <see cref="UsageRepository"/> 与 <see cref="AppRuleRepository"/>。</summary>
public sealed class LocalTimeStore(UsageRepository usage, AppRuleRepository rules) : ITimeStore
{
    public Task<UsageRange> GetRangeAsync(DateTimeOffset from, DateTimeOffset toExclusive, CancellationToken ct = default) =>
        usage.GetRangeAsync(from, toExclusive, ct);
    public Task<List<AppRule>> GetAppRulesAsync(CancellationToken ct = default) => rules.GetAllAsync(ct);
    public Task SetAppKindAsync(string appId, string appName, AppKind kind, CancellationToken ct = default) =>
        rules.SetKindAsync(appId, appName, kind, ct);
    public Task<bool> ClearAppRuleAsync(string appId, CancellationToken ct = default) => rules.ClearAsync(appId, ct);
}
