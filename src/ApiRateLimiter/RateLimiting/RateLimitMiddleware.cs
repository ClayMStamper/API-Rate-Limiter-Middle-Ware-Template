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

    // The cap is part of the key, so a config edit takes effect as a new partition.
    // Unused partitions are cleaned up by the framework.
    private readonly PartitionedRateLimiter<(string? OrgId, int Max)> _slots =
        PartitionedRateLimiter.Create<(string? OrgId, int Max), (string? OrgId, int Max)>(org =>
            RateLimitPartition.GetConcurrencyLimiter(org, _ => new() { PermitLimit = org.Max, QueueLimit = 0 }));

    public async Task InvokeAsync(HttpContext context)
    {
        RateLimitLease? slot = null;
        Rejection? rejection = null;
        try
        {
            var config = configSource.Current;
            // Matching on the route the router chose, not the URL text, means a
            // differently spelled path can't reach a handler without its limit.
            var route = ApiRoutes.PatternOf(context.GetEndpoint());
            if (route is null || !config.ExemptRoutes.Contains(route, StringComparer.OrdinalIgnoreCase))
            {
                var orgId = context.User.FindFirst(ApiKeyAuthentication.OrgIdClaim)?.Value;
                var maxConcurrent = config.LimitsFor(orgId).Limits.MaxConcurrent;

                // Slot first: if there isn't one, the request must not spend any tokens.
                slot = _slots.AttemptAcquire((orgId, maxConcurrent));
                rejection = slot.IsAcquired
                    ? await CheckRatesAsync(context, config, orgId, route)
                    : Reject("org-concurrency", $"Organization limit of {maxConcurrent} concurrent requests", retryAfterSeconds: 1);

                if (rejection is not null)
                {
                    logger.LogWarning(
                        "Rate limited ({Mode}) org {OrgId} on {Limit} for route {Route}",
                        config.Mode, orgId ?? "(anonymous)", rejection.Limit, route ?? "(unmatched)");
                    if (config.Mode == RateLimitMode.Shadow) rejection = null;
                }
            }
        }
        catch (Exception e)
        {
            // Fail open: a limiter fault should not become a full API outage.
            logger.LogError(e, "Rate limit check failed; allowing the request");
        }

        // Releases the slot however the request ends: success, exception or disconnect.
        using (slot)
        {
            if (rejection is null)
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = rejection.RetryAfterSeconds.ToString();
            await context.Response.WriteAsJsonAsync(new { error = rejection }, context.RequestAborted);
        }
    }

    private async ValueTask<Rejection?> CheckRatesAsync(HttpContext context, RateLimitConfig config, string? orgId, string? route)
    {
        var limits = LimitsThatApply(config, orgId, context.Request.Method, route);
        var checks = limits.ConvertAll(l => new LimitCheck(new BucketKey(orgId, l.Name), l.Limit));
        var decision = await store.ConsumeAsync(checks, context.RequestAborted);

        var outcomes = limits.Zip(decision.States, (limit, state) => (Applied: limit, State: state)).ToList();
        var tightest = outcomes.MinBy(o => o.State.Remaining);
        context.Response.Headers["X-RateLimit-Limit"] = tightest.Applied.Limit.PerMinute.ToString();
        context.Response.Headers["X-RateLimit-Remaining"] = tightest.State.Remaining.ToString();
        if (decision.Allowed) return null;

        // Several limits can be exhausted at once; report the one that clears last.
        var (blocking, blocked) = outcomes.MaxBy(o => o.State.RetryAfter);
        return Reject(
            blocking.Name,
            $"{blocking.Description} limit of {blocking.Limit.PerMinute} requests per minute",
            Math.Max(1, (int)Math.Ceiling(blocked.RetryAfter.TotalSeconds)));
    }

    private static Rejection Reject(string limit, string description, int retryAfterSeconds) =>
        new("rate_limit_exceeded", $"{description} exceeded. Retry in {retryAfterSeconds}s.", limit, retryAfterSeconds);

    /// <summary>Every limit that applies to this request. All must pass.</summary>
    private static List<AppliedLimit> LimitsThatApply(RateLimitConfig config, string? orgId, string method, string? route)
    {
        var (tier, org) = config.LimitsFor(orgId);
        var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

        List<AppliedLimit> applied = [new("org-total", "Organization", org.Total)];
        if (!isRead) applied.Add(new("org-write", "Write", org.Write));
        foreach (var rule in config.Endpoints)
        {
            if (HttpMethods.Equals(rule.Method, method) && string.Equals(rule.Route, route, StringComparison.OrdinalIgnoreCase))
            {
                applied.Add(new($"endpoint:{rule.Name}", $"Endpoint {rule.Name}", rule.Limits[tier]));
            }
        }
        return applied;
    }
}
