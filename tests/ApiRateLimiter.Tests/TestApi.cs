using System.Net;
using System.Text.Json.Nodes;
using ApiRateLimiter.RateLimiting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;

namespace ApiRateLimiter.Tests;

/// <summary>Runs the real sample API in memory, on a clock the test controls.</summary>
public sealed class TestApi : WebApplicationFactory<Program>
{
    private readonly string _configFile = Path.GetTempFileName();
    private readonly Action<IServiceCollection> _configureServices;

    public TestApi(Action<JsonNode>? editConfig = null, Action<IServiceCollection>? configureServices = null)
    {
        _configureServices = configureServices ?? (_ => { });
        WriteConfig(editConfig ?? (_ => { }));
    }

    public FakeTimeProvider Clock { get; } = new();
    public FakeLogCollector Logs => Services.GetFakeLogCollector();

    public static JsonNode ShippedConfig() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "rate-limits.json")))!;

    /// <summary>
    /// Writes the shipped config with some edits applied. Concurrency caps start out
    /// of the way so that rate tests can send requests in parallel.
    /// </summary>
    public void WriteConfig(Action<JsonNode> edit)
    {
        var config = ShippedConfig();
        foreach (var (_, tier) in config["tiers"]!.AsObject())
        {
            tier!["maxConcurrent"] = 10_000;
            tier["maxConcurrentWrites"] = 9_999;
        }
        edit(config);
        WriteConfig(config.ToJsonString());
    }

    public void WriteConfig(string contents) => File.WriteAllText(_configFile, contents);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(RateLimitingExtensions.ConfigFileSetting, _configFile);
        builder.ConfigureLogging(logging => logging.ClearProviders().AddFakeLogging());
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            _configureServices(services);
        });
    }

    public Task<HttpResponseMessage> Send(string method, string path, string? org = "acme", string? orgHeader = null, CancellationToken cancel = default)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (org is not null) request.Headers.Add("X-Api-Key", $"demo-key-{org}");
        if (orgHeader is not null) request.Headers.Add("X-Org-Id", orgHeader);
        return Server.CreateClient().SendAsync(request, cancel);
    }

    /// <summary>Sends requests concurrently and returns how many succeeded and how many got a 429.</summary>
    public async Task<(int Ok, int Limited)> SendMany(int count, string method, string path, string? org = "acme")
    {
        // Start the server first: it is created lazily, and concurrent first requests
        // would each start their own, with separate counters.
        _ = Server;
        var responses = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(() => Send(method, path, org))));
        return (responses.Count(r => r.IsSuccessStatusCode),
            responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        File.Delete(_configFile);
    }
}
