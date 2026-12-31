using DayManager.Core.Entities;
using DayManager.Core.Enums;
using DayManager.Core.Modules.Time;

namespace DayManager.App.Modules.Time;

/// <summary>
/// 界面对「时间统计与应用归类」的窄接口（为后续跨端时间账同步预留）。
/// </summary>
public interface ITimeStore
{
    Task<UsageRange> GetRangeAsync(DateTimeOffset from, DateTimeOffset toExclusive, CancellationToken ct = default);
    Task<List<AppRule>> GetAppRulesAsync(CancellationToken ct = default);
    Task SetAppKindAsync(string appId, string appName, AppKind kind, CancellationToken ct = default);
    Task<bool> ClearAppRuleAsync(string appId, CancellationToken ct = default);
}
