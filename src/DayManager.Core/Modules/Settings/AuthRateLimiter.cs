using System.Collections.Concurrent;

namespace DayManager.Core.Modules.Settings;

/// <summary>
/// Phase 3 · P3-4 公网防爆破 IP 限流器（用于 /api/auth/login 与 /api/auth/register）。
/// </summary>
public sealed class AuthRateLimiter
{
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _buckets = new(StringComparer.OrdinalIgnoreCase);

    public AuthRateLimiter(int maxAttempts = 15, TimeSpan? window = null)
    {
        _maxAttempts = Math.Max(1, maxAttempts);
        _window = window ?? TimeSpan.FromMinutes(5);
    }

    public bool TryAcquire(string ipKey, DateTimeOffset? nowOverride = null)
    {
        var key = string.IsNullOrWhiteSpace(ipKey) ? "unknown" : ipKey.Trim();
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        if (_buckets.Count > 1024)
        {
            PruneExpired(now);
        }

        var queue = _buckets.GetOrAdd(key, _ => new Queue<DateTimeOffset>());

        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > _window)
            {
                queue.Dequeue();
            }

            if (queue.Count >= _maxAttempts)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var kv in _buckets)
        {
            lock (kv.Value)
            {
                while (kv.Value.Count > 0 && now - kv.Value.Peek() > _window)
                {
                    kv.Value.Dequeue();
                }

                if (kv.Value.Count == 0)
                {
                    _buckets.TryRemove(kv.Key, out _);
                }
            }
        }
    }
}
