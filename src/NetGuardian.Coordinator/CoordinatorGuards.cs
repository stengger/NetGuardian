using System.Net;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.Coordinator;

/// <summary>有界时间戳 + Nonce 防重放校验器。</summary>
internal sealed class ReplayNonceCache(Func<DateTimeOffset> clock, int maxEntries = 10000)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _seen = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, long ExpiryMs)> _order = new();

    public (bool Allowed, string? ErrorCode) Validate(string scope, string? timestampHeader, string? nonceHeader)
    {
        if (string.IsNullOrWhiteSpace(timestampHeader) || !long.TryParse(timestampHeader, out var tsMs))
            return (false, "missing_timestamp");
        if (string.IsNullOrWhiteSpace(nonceHeader) || nonceHeader.Length is < 16 or > 64 || !nonceHeader.All(Uri.IsHexDigit))
            return (false, "invalid_nonce");

        var nowMs = clock().ToUnixTimeMilliseconds();
        var windowMs = CoordinatorProtocol.ReplayWindowSeconds * 1000L;
        if (Math.Abs(nowMs - tsMs) > windowMs)
            return (false, "clock_skew");

        var key = $"{scope}:{nonceHeader.ToUpperInvariant()}";
        var expiryMs = nowMs + windowMs * 2;
        lock (_gate)
        {
            PruneLocked(nowMs);
            if (_seen.ContainsKey(key)) return (false, "replay_detected");
            while (_seen.Count >= maxEntries && _order.TryDequeue(out var oldest))
                _seen.Remove(oldest.Key);
            _seen[key] = expiryMs;
            _order.Enqueue((key, expiryMs));
            return (true, null);
        }
    }

    private void PruneLocked(long nowMs)
    {
        while (_order.TryPeek(out var head) && head.ExpiryMs <= nowMs)
        {
            _order.Dequeue();
            if (_seen.TryGetValue(head.Key, out var currentExpiry) && currentExpiry <= nowMs)
                _seen.Remove(head.Key);
        }
    }
}

/// <summary>有界按源 IP 与按凭据的滑动窗口限流器。</summary>
internal sealed class SlidingWindowRateLimiter(Func<DateTimeOffset> clock, int limitPerMinute, int maxBuckets = 4096)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<long>> _buckets = new(StringComparer.Ordinal);
    private readonly Queue<string> _bucketOrder = new();

    public bool TryAcquire(string key, out int retryAfterSeconds)
    {
        var nowMs = clock().ToUnixTimeMilliseconds();
        var cutoff = nowMs - 60_000;
        lock (_gate)
        {
            if (!_buckets.TryGetValue(key, out var queue))
            {
                if (_buckets.Count >= maxBuckets) PruneStaleLocked(cutoff);
                if (_buckets.Count >= maxBuckets && _bucketOrder.TryDequeue(out var evict))
                    _buckets.Remove(evict);
                queue = new Queue<long>();
                _buckets[key] = queue;
                _bucketOrder.Enqueue(key);
            }

            while (queue.TryPeek(out var ts) && ts <= cutoff) queue.Dequeue();
            if (queue.Count >= limitPerMinute)
            {
                var oldest = queue.Peek();
                retryAfterSeconds = (int)Math.Clamp((oldest + 60_000 - nowMs + 999) / 1000, 1, 60);
                return false;
            }
            queue.Enqueue(nowMs);
            retryAfterSeconds = 0;
            return true;
        }
    }

    private void PruneStaleLocked(long cutoff)
    {
        var count = _bucketOrder.Count;
        for (var i = 0; i < count; i++)
        {
            var k = _bucketOrder.Dequeue();
            if (_buckets.TryGetValue(k, out var q))
            {
                while (q.TryPeek(out var ts) && ts <= cutoff) q.Dequeue();
                if (q.Count == 0) { _buckets.Remove(k); continue; }
                _bucketOrder.Enqueue(k);
            }
        }
    }

    public static string RemoteKey(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress ?? IPAddress.None;
        return "ip:" + (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString());
    }
}
