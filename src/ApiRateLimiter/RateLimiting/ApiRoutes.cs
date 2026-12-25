namespace ApiRateLimiter.RateLimiting;

/// <summary>Turns ASP.NET endpoints into the route names used in the config file.</summary>
public static class ApiRoutes
{
    /// <summary>For example "/v1/orders/{id}", or null if no route matched.</summary>
    public static string? PatternOf(Endpoint? endpoint) =>
        endpoint is RouteEndpoint route ? "/" + route.RoutePattern.RawText?.Trim('/') : null;

    /// <summary>Every route served, as "METHOD /pattern".</summary>
    public static IReadOnlySet<string> All(EndpointDataSource source) =>
        source.Endpoints
            .SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
                .Select(method => $"{method} {PatternOf(e)}") ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
