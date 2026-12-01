using System.Diagnostics;

namespace AWXDownloader.Core;

/// <summary>
/// Token bucket shared by every connection. Callers report bytes after reading them and are
/// delayed in proportion to the debt they created, which slows the next read and lets TCP
/// back-pressure the server.
/// </summary>
public sealed class RateLimiter
{
    private readonly object _lock = new();
    private long _bytesPerSecond;
    private double _tokens;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    /// <summary>0 or less means unlimited. Safe to change while downloads are running.</summary>
    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            lock (_lock)
            {
                _bytesPerSecond = Math.Max(0, value);
                _tokens = 0;
                _lastTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>Largest read worth doing, so a low limit is spread out instead of arriving in bursts.</summary>
    public int ChunkSize(int bufferSize)
    {
        var limit = BytesPerSecond;
        if (limit <= 0) return bufferSize;
        return (int)Math.Clamp(limit / 8, 1024, bufferSize);
    }

    public async ValueTask AcquireAsync(int bytes, CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock)
        {
            var limit = _bytesPerSecond;
            if (limit <= 0) return;

            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
            _lastTimestamp = now;

            // Idle time earns at most a quarter second of credit, so a pause cannot fund a burst.
            _tokens = Math.Min(limit / 4.0, _tokens + elapsed * limit) - bytes;
            if (_tokens >= 0) return;
            wait = TimeSpan.FromSeconds(-_tokens / limit);
        }
        await Task.Delay(wait, ct).ConfigureAwait(false);
    }
}
