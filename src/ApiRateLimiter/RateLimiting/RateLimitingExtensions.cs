namespace ApiRateLimiter.RateLimiting;

public static class RateLimitingExtensions
{
    public const string ConfigFileSetting = "RateLimiting:ConfigFile";

    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IBucketStore, MemoryBucketStore>();
        services.AddSingleton(sp => new RateLimitConfigSource(
            Path.Combine(
                sp.GetRequiredService<IHostEnvironment>().ContentRootPath,
                sp.GetRequiredService<IConfiguration>()[ConfigFileSetting] ?? "rate-limits.json"),
            ApiRoutes.All(sp.GetRequiredService<EndpointDataSource>()),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RateLimitConfigSource>>()));
        return services;
    }

    /// <summary>Call after UseAuthentication and before UseAuthorization.</summary>
    public static IApplicationBuilder UseApiRateLimiting(this IApplicationBuilder app) =>
        app.UseMiddleware<RateLimitMiddleware>();
}
