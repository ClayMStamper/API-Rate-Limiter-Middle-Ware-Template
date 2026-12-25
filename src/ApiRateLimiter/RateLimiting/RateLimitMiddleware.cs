using System.Threading.RateLimiting;

namespace ApiRateLimiter.RateLimiting;

/// <summary>
/// Runs after routing and authentication, and before authorization, so that
/// requests about to get a 401 are limited too.
/// </summary>
public sealed class RateLimitMiddleware(
    RequestDelegate next, RateLimitConfigSource configSource, IBucketStore store, ILogger<RateLimitMiddleware> logger)
{
    private sealed record AppliedLimit(string Name, string Description, Limit Limit);

    private sealed record Rejection(string Code, string Message, string Limit, int RetryAfterSeconds);

    private readonly record struct SeatPool(string? OrgId, string LimitName, string Description, int Max);

    // The cap is part of the key, so a config edit takes effect as a new pool.
    // Unused pools are cleaned up by the framework.
    private readonly PartitionedRateLimiter<SeatPool> _seats =
        PartitionedRateLimiter.Create<SeatPool, SeatPool>(pool =>
            RateLimitPartition.GetConcurrencyLimiter(pool, _ => new() { PermitLimit = pool.Max, QueueLimit = 0 }));

    public async Task InvokeAsync(HttpContext context)
    {
        List<RateLimitLease> seats = [];
        try
        {
            if (await CheckAsync(context, seats) is not { } rejection)
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = rejection.RetryAfterSeconds.ToString();
            await context.Response.WriteAsJsonAsync(new { error = rejection }, context.RequestAborted);
        }
        finally
        {
            // However the request ends: success, exception or disconnect.
            seats.ForEach(seat => seat.Dispose());
        }
    }

    /// <summary>Returns why the request must be refused, or null to let it through.</summary>
    /// <param name="context">The request.</param>
    /// <param name="seats">Receives the seats taken. The caller returns them when the request ends.</param>
    private async ValueTask<Rejection?> CheckAsync(HttpContext context, List<RateLimitLease> seats)
    {
        try
        {
            var config = configSource.Current;
            // Matching on the route the router chose, not the URL text, means a
            // differently spelled path can't reach a handler without its limit.
            var route = ApiRoutes.PatternOf(context.GetEndpoint());
            if (route is not null && config.ExemptRoutes.Contains(route, StringComparer.OrdinalIgnoreCase)) return null;

            var orgId = context.User.FindFirst(ApiKeyAuthentication.OrgIdClaim)?.Value;
            var (tier, limits) = config.LimitsFor(orgId);

            // Seats first: they are given back, so a refusal here costs the org nothing.
            var rejection = TakeSeats(limits, orgId, context.Request.Method, seats)
                ?? await SpendTokensAsync(context, LimitsThatApply(config, tier, limits, context.Request.Method, route), orgId);
            if (rejection is null) return null;

            logger.LogWarning(
                "Rate limited ({Mode}) org {OrgId} on {Limit} for route {Route}",
                limits.Mode, orgId ?? "(anonymous)", rejection.Limit, route ?? "(unmatched)");
            return limits.Mode == RateLimitMode.Shadow ? null : rejection;
        }
        catch (Exception e)
        {
            // Fail open: a limiter fault should not become a full API outage.
            logger.LogError(e, "Rate limit check failed; allowing the request");
            return null;
        }
    }

    private Rejection? TakeSeats(TierLimits limits, string? orgId, string method, List<RateLimitLease> seats)
    {
        // Write seat first, so a flood of refused writes never touches the seats reads need.
        List<SeatPool> pools = [];
        if (!IsRead(method)) pools.Add(new(orgId, "org-write-concurrency", "concurrent writes", limits.MaxConcurrentWrites));
        pools.Add(new(orgId, "org-concurrency", "concurrent requests", limits.MaxConcurrent));

        foreach (var pool in pools)
        {
            var seat = _seats.AttemptAcquire(pool);
            seats.Add(seat);
            // Nobody knows when a seat will free up, so the wait is a fixed guess.
            if (!seat.IsAcquired) return Reject(pool.LimitName, $"Organization limit of {pool.Max} {pool.Description}", 1);
        }
        return null;
    }

    private async ValueTask<Rejection?> SpendTokensAsync(HttpContext context, List<AppliedLimit> limits, string? orgId)
    {
        var checks = limits.ConvertAll(l => new LimitCheck(new BucketKey(orgId, l.Name), l.Limit));
        var decision = await store.ConsumeAsync(checks, context.RequestAborted);

        // Describe one limit in both headers and body: the closest to running out or,
        // when several have, the one that clears last.
        var (applied, state) = limits.Zip(decision.States)
            .OrderByDescending(o => o.Second.RetryAfter).ThenBy(o => o.Second.Remaining).First();
        context.Response.Headers["X-RateLimit-Limit"] = applied.Limit.PerMinute.ToString();
        context.Response.Headers["X-RateLimit-Remaining"] = state.Remaining.ToString();
        if (decision.Allowed) return null;

        return Reject(
            applied.Name,
            $"{applied.Description} limit of {applied.Limit.PerMinute} requests per minute",
            Math.Max(1, (int)Math.Ceiling(state.RetryAfter.TotalSeconds)));
    }

    private static Rejection Reject(string limit, string description, int retryAfterSeconds) =>
        new("rate_limit_exceeded", $"{description} exceeded. Retry in {retryAfterSeconds}s.", limit, retryAfterSeconds);

    /// <summary>Every limit that applies to this request. All must pass.</summary>
    private static List<AppliedLimit> LimitsThatApply(
        RateLimitConfig config, string tier, TierLimits org, string method, string? route)
    {
        List<AppliedLimit> applied = [new("org-total", "Organization", org.Total)];
        if (!IsRead(method)) applied.Add(new("org-write", "Write", org.Write));
        foreach (var rule in config.Endpoints)
        {
            if (HttpMethods.Equals(rule.Method, method) && string.Equals(rule.Route, route, StringComparison.OrdinalIgnoreCase))
            {
                applied.Add(new($"endpoint:{rule.Name}", $"Endpoint {rule.Name}", rule.Limits[tier]));
            }
        }
        return applied;
    }

    private static bool IsRead(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
}
