using System;
using System.Collections.Concurrent;

namespace Spokes_Server.Core.Services.Communication.Integrations;

public readonly record struct RateLimitOutcome(bool Allowed, int Limit, int Remaining, int RetryAfterSeconds);

/// <summary>
/// Thread-safe per-key sliding-window rate limiter protecting disk persistence and push relays
/// from webhook/bot storms.
/// </summary>
public class IntegrationRateLimiter
{
    private sealed class WindowBucket
    {
        public readonly object Sync = new();
        public long WindowStartTicks;
        public int Count;
    }

    private readonly ConcurrentDictionary<string, WindowBucket> _buckets = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    public IntegrationRateLimiter(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public RateLimitOutcome TryAcquire(string key, int limitPerMinute)
    {
        if (limitPerMinute <= 0)
        {
            return new RateLimitOutcome(true, 0, int.MaxValue, 0);
        }

        var nowTicks = _clock.GetUtcNow().UtcTicks;
        var windowTicks = TimeSpan.TicksPerMinute;

        var bucket = _buckets.GetOrAdd(key, _ => new WindowBucket { WindowStartTicks = nowTicks, Count = 0 });

        lock (bucket.Sync)
        {
            if (nowTicks - bucket.WindowStartTicks >= windowTicks)
            {
                bucket.WindowStartTicks = nowTicks;
                bucket.Count = 0;
            }

            if (bucket.Count >= limitPerMinute)
            {
                var remainingTicks = Math.Max(TimeSpan.TicksPerSecond, windowTicks - (nowTicks - bucket.WindowStartTicks));
                var retryAfterSeconds = (int)Math.Ceiling(remainingTicks / (double)TimeSpan.TicksPerSecond);
                return new RateLimitOutcome(false, limitPerMinute, 0, Math.Max(1, retryAfterSeconds));
            }

            bucket.Count++;
            return new RateLimitOutcome(true, limitPerMinute, Math.Max(0, limitPerMinute - bucket.Count), 0);
        }
    }
}
