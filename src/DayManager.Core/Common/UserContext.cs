namespace DayManager.Core.Common;

/// <summary>
/// 当前异步执行流的用户隔离上下文（Phase 1 · WP6）。
/// - null = 本地单机模式（兼容历史单机库与无登录调用）；
/// - 非 null = 严格按该 UserId 过滤并自动归属新写入的所有核心业务表。
/// </summary>
public static class UserContext
{
    private static readonly AsyncLocal<Guid?> CurrentHolder = new();

    public static Guid? CurrentUserId
    {
        get => CurrentHolder.Value;
        set => CurrentHolder.Value = value;
    }

    public static IDisposable BeginScope(Guid? userId)
    {
        var previous = CurrentHolder.Value;
        CurrentHolder.Value = userId;
        return new Scope(previous);
    }

    private sealed class Scope(Guid? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentHolder.Value = previous;
        }
    }
}
