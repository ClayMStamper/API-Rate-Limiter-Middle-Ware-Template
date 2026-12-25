namespace ApiRateLimiter.RateLimiting;

/// <summary>Identifies one token bucket. A null org is the shared anonymous caller.</summary>
public readonly record struct BucketKey(string? OrgId, string LimitName);

public readonly record struct LimitCheck(BucketKey Key, Limit Limit);

public readonly record struct LimitState(int Remaining, TimeSpan RetryAfter);

public readonly record struct Decision(bool Allowed, LimitState[] States);

/// <summary>
/// The seam for a shared store such as Redis. It receives every limit a request
/// must satisfy and makes one atomic, all-or-nothing decision.
/// </summary>
public interface IBucketStore
{
    ValueTask<Decision> ConsumeAsync(IReadOnlyList<LimitCheck> checks, CancellationToken cancellationToken);
}

public sealed class MemoryBucketStore : IBucketStore, IDisposable
{
    private const double Epsilon = 1e-9; // Absorbs float error so waiting exactly Retry-After works.
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly record struct Bucket(double Tokens, long UpdatedAt, Limit Limit);

    // One lock for everything. A decision spans several buckets, and the critical
    // section is arithmetic only, so finer-grained locking isn't worth its risk.
    private readonly Lock _gate = new();
    private readonly Dictionary<BucketKey, Bucket> _buckets = [];
    private readonly TimeProvider _time;
    private readonly ITimer _sweepTimer;

    public MemoryBucketStore(TimeProvider time)
    {
        _time = time;
        _sweepTimer = time.CreateTimer(_ => Sweep(), null, SweepInterval, SweepInterval);
    }

    public int Count
    {
        get { lock (_gate) return _buckets.Count; }
    }

    public ValueTask<Decision> ConsumeAsync(IReadOnlyList<LimitCheck> checks, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Consume(checks));

    private Decision Consume(IReadOnlyList<LimitCheck> checks)
    {
        var tokens = new double[checks.Count];
        var allowed = true;

        lock (_gate)
        {
            // Monotonic, so an NTP step can't refill or freeze buckets. Read inside
            // the lock so time never runs backwards between two decisions.
            var now = _time.GetTimestamp();
            for (var i = 0; i < tokens.Length; i++)
            {
                tokens[i] = TokensAt(now, checks[i].Key, checks[i].Limit);
                allowed &= HasToken(tokens[i]);
            }

            // All or nothing: a request rejected by one limit must not spend the others.
            if (allowed)
            {
                for (var i = 0; i < tokens.Length; i++)
                {
                    tokens[i] = Math.Max(0, tokens[i] - 1);
                    _buckets[checks[i].Key] = new Bucket(tokens[i], now, checks[i].Limit);
                }
            }
        }

        var states = new LimitState[tokens.Length];
        for (var i = 0; i < states.Length; i++)
        {
            var retryAfter = allowed || HasToken(tokens[i])
                ? TimeSpan.Zero
                : TimeUntilToken(tokens[i], checks[i].Limit);
            states[i] = new LimitState((int)(tokens[i] + Epsilon), retryAfter);
        }
        return new Decision(allowed, states);
    }

    /// <summary>A full bucket is identical to an absent one, so dropping it loses nothing.</summary>
    private void Sweep()
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            foreach (var (key, bucket) in _buckets)
            {
                if (TokensAt(now, key, bucket.Limit) >= bucket.Limit.Capacity) _buckets.Remove(key);
            }
        }
    }

    private double TokensAt(long now, BucketKey key, Limit limit)
    {
        if (!_buckets.TryGetValue(key, out var bucket)) return limit.Capacity;
        var refill = _time.GetElapsedTime(bucket.UpdatedAt, now).TotalMinutes * limit.PerMinute;
        return Math.Min(limit.Capacity, bucket.Tokens + refill);
    }

    /// <summary>Rounds up: TimeSpan truncates to 100ns, which would tell clients to retry too early.</summary>
    private static TimeSpan TimeUntilToken(double tokens, Limit limit) =>
        TimeSpan.FromTicks((long)Math.Ceiling((1 - tokens) / limit.PerMinute * TimeSpan.TicksPerMinute));

    private static bool HasToken(double tokens) => tokens >= 1 - Epsilon;

    public void Dispose() => _sweepTimer.Dispose();
}
