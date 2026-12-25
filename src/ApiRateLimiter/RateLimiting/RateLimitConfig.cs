using System.Text.Json;
using System.Text.Json.Serialization;

namespace ApiRateLimiter.RateLimiting;

public enum RateLimitMode { Enforce, Shadow }

/// <param name="PerMinute">Sustained rate.</param>
/// <param name="Burst">How many requests may arrive at once. Defaults to PerMinute.</param>
public sealed record Limit(double PerMinute, double? Burst = null)
{
    [JsonIgnore]
    public double Capacity => Burst ?? PerMinute;
}

/// <param name="MaxConcurrent">How many of an org's requests may be running at once.</param>
/// <param name="MaxConcurrentWrites">How many of those may be writes. The rest stay free for reads.</param>
/// <param name="Mode">Shadow logs what would be refused without refusing it. Set per tier so that
/// rehearsing limits on one tier leaves the others protected.</param>
public sealed record TierLimits(
    Limit Total, Limit Write, int MaxConcurrent, int MaxConcurrentWrites, RateLimitMode Mode = RateLimitMode.Enforce);

public sealed record OrgLimits(
    string? Tier = null, Limit? Total = null, Limit? Write = null, int? MaxConcurrent = null, int? MaxConcurrentWrites = null);

public sealed record EndpointLimit(string Name, string Method, string Route, Dictionary<string, Limit> Limits);

/// <summary>The schema of rate-limits.json.</summary>
public sealed record RateLimitConfig
{
    public const string AnonymousTier = "anonymous";

    // Strict rejects unknown, missing, duplicate and null settings, so a typo
    // fails loudly instead of silently disabling a limit.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    public required string DefaultTier { get; init; }
    public required Dictionary<string, TierLimits> Tiers { get; init; }
    public Dictionary<string, OrgLimits> Orgs { get; init; } = [];
    public EndpointLimit[] Endpoints { get; init; } = [];
    public string[] ExemptRoutes { get; init; } = [];

    public (string Tier, TierLimits Limits) LimitsFor(string? orgId)
    {
        if (orgId is null) return (AnonymousTier, Tiers[AnonymousTier]);
        var org = Orgs.GetValueOrDefault(orgId);
        var tierName = org?.Tier ?? DefaultTier;
        var tier = Tiers[tierName];
        return (tierName, tier with
        {
            Total = org?.Total ?? tier.Total,
            Write = org?.Write ?? tier.Write,
            MaxConcurrent = org?.MaxConcurrent ?? tier.MaxConcurrent,
            MaxConcurrentWrites = org?.MaxConcurrentWrites ?? tier.MaxConcurrentWrites,
        });
    }

    /// <param name="json">Contents of rate-limits.json.</param>
    /// <param name="knownRoutes">Every route the API serves, as "METHOD /pattern".</param>
    public static RateLimitConfig Parse(string json, IReadOnlySet<string> knownRoutes)
    {
        var config = JsonSerializer.Deserialize<RateLimitConfig>(json, Json)
            ?? throw new JsonException("Rate limit config is empty.");
        var errors = config.Validate(knownRoutes).ToList();
        return errors.Count == 0
            ? config
            : throw new JsonException($"Invalid rate limit config:\n  - {string.Join("\n  - ", errors)}");
    }

    private IEnumerable<string> Validate(IReadOnlySet<string> knownRoutes)
    {
        foreach (var required in new[] { DefaultTier, AnonymousTier }.Distinct())
        {
            if (!Tiers.ContainsKey(required)) yield return $"tiers must define \"{required}\"";
        }

        foreach (var (name, tier) in Tiers)
        {
            foreach (var error in ValidateTier(tier, $"tiers.{name}")) yield return error;
        }

        foreach (var (id, org) in Orgs)
        {
            if (!Tiers.ContainsKey(org.Tier ?? DefaultTier))
            {
                yield return $"orgs.{id}: tier \"{org.Tier ?? DefaultTier}\" is not defined";
                continue;
            }
            foreach (var error in ValidateTier(LimitsFor(id).Limits, $"orgs.{id}")) yield return error;
        }

        foreach (var duplicate in Endpoints.GroupBy(e => e.Name).Where(g => g.Count() > 1))
        {
            yield return $"endpoints: name \"{duplicate.Key}\" is used more than once";
        }

        foreach (var endpoint in Endpoints)
        {
            var at = $"endpoints.{endpoint.Name}";
            var route = $"{endpoint.Method} {endpoint.Route}";
            if (!knownRoutes.Contains(route)) yield return $"{at}: the API has no route \"{route}\"";
            // A missing tier would mean "unlimited" by accident.
            foreach (var tier in Tiers.Keys.Except(endpoint.Limits.Keys)) yield return $"{at}: limits must define \"{tier}\"";
            foreach (var tier in endpoint.Limits.Keys.Except(Tiers.Keys)) yield return $"{at}: tier \"{tier}\" is not defined";
            foreach (var (tier, limit) in endpoint.Limits)
            {
                foreach (var error in ValidateLimit(limit, $"{at}.limits.{tier}")) yield return error;
            }
        }

        foreach (var route in ExemptRoutes)
        {
            if (!knownRoutes.Any(known => known.EndsWith($" {route}", StringComparison.OrdinalIgnoreCase)))
            {
                yield return $"exemptRoutes: the API has no route \"{route}\"";
            }
        }
    }

    private static IEnumerable<string> ValidateTier(TierLimits limits, string at)
    {
        foreach (var error in ValidateLimit(limits.Total, $"{at}.total")) yield return error;
        foreach (var error in ValidateLimit(limits.Write, $"{at}.write")) yield return error;
        if (limits.Write.PerMinute >= limits.Total.PerMinute) yield return $"{at}: write.perMinute must be lower than total.perMinute";
        if (limits.MaxConcurrentWrites < 1) yield return $"{at}.maxConcurrentWrites must be at least 1";
        if (limits.MaxConcurrentWrites >= limits.MaxConcurrent) yield return $"{at}: maxConcurrentWrites must be lower than maxConcurrent";
    }

    private static IEnumerable<string> ValidateLimit(Limit limit, string at)
    {
        if (!double.IsFinite(limit.PerMinute) || limit.PerMinute <= 0) yield return $"{at}.perMinute must be greater than 0";
        // A bucket smaller than one token could never admit a request.
        if (!double.IsFinite(limit.Capacity) || limit.Capacity < 1) yield return $"{at}.burst must be at least 1";
    }
}
