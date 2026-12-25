using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApiRateLimiter.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ApiRateLimiter.Tests;

public class RateLimitingTests
{
    private static async Task<JsonNode> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonNode>())!["error"]!;

    [Fact]
    public async Task Standard_org_gets_100_requests_then_a_429_naming_the_limit()
    {
        using var api = new TestApi();
        Assert.Equal((100, 0), await api.SendMany(100, "GET", "/v1/orders"));

        var response = await api.Send("GET", "/v1/orders");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("Retry-After").Single());
        var error = await ErrorOf(response);
        Assert.Equal("org-total", (string?)error["limit"]);
        Assert.Contains("limit of 100 requests per minute", (string?)error["message"]);
    }

    [Fact]
    public async Task Orgs_are_isolated_and_premium_has_its_own_threshold()
    {
        using var api = new TestApi();
        await api.SendMany(101, "GET", "/v1/orders", "acme");
        Assert.Equal((500, 1), await api.SendMany(501, "GET", "/v1/orders", "globex"));
    }

    [Fact]
    public async Task Org_override_replaces_the_tier_limit()
    {
        using var api = new TestApi();
        Assert.Equal((5, 1), await api.SendMany(6, "POST", "/v1/orders", "initech"));
    }

    [Fact]
    public async Task Writes_share_a_stricter_limit_and_exhausting_it_leaves_reads_working()
    {
        using var api = new TestApi();
        await api.SendMany(10, "POST", "/v1/orders");
        await api.SendMany(10, "PUT", "/v1/orders/1");
        Assert.Equal((10, 40), await api.SendMany(50, "DELETE", "/v1/orders/1"));
        Assert.Equal("org-write", (string?)(await ErrorOf(await api.Send("POST", "/v1/orders")))["limit"]);

        // Exactly 70 left: the rejected writes above did not spend the org total.
        Assert.Equal((70, 1), await api.SendMany(71, "GET", "/v1/orders"));
    }

    [Fact]
    public async Task Headers_and_body_describe_the_same_limit()
    {
        using var api = new TestApi(config =>
        {
            config["tiers"]!["standard"]!["total"]!["burst"] = 5;
            config["tiers"]!["standard"]!["write"]!["burst"] = 5;
        });
        await api.SendMany(5, "POST", "/v1/exports"); // Exhausts all three limits at once.
        var response = await api.Send("POST", "/v1/exports");
        Assert.Equal("endpoint:create-export", (string?)(await ErrorOf(response))["limit"]);
        Assert.Equal("5", response.Headers.GetValues("X-RateLimit-Limit").Single());
    }

    [Theory]
    [InlineData("/v1/exports")]
    [InlineData("/V1/Exports")]
    [InlineData("/v1/exports/")]
    [InlineData("/v1/%65xports")]
    [InlineData("/v1/exports?x=1")]
    public async Task Endpoint_limit_cannot_be_dodged_by_spelling_the_path_differently(string path)
    {
        using var api = new TestApi();
        Assert.Equal((5, 0), await api.SendMany(5, "POST", "/v1/exports"));
        var response = await api.Send("POST", path);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("endpoint:create-export", (string?)(await ErrorOf(response))["limit"]);
    }

    [Fact]
    public async Task Waiting_exactly_retry_after_is_enough_and_a_second_less_is_not()
    {
        using var api = new TestApi();
        await api.SendMany(5, "POST", "/v1/exports");
        var retryAfter = (await api.Send("POST", "/v1/exports")).Headers.RetryAfter!.Delta!.Value;
        Assert.Equal(TimeSpan.FromSeconds(12), retryAfter); // 5 per minute = one every 12s

        api.Clock.Advance(retryAfter - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.Send("POST", "/v1/exports")).StatusCode);
        api.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.Accepted, (await api.Send("POST", "/v1/exports")).StatusCode);
    }

    [Fact]
    public async Task Sustained_load_is_held_to_the_configured_rate()
    {
        using var api = new TestApi();
        await api.SendMany(100, "GET", "/v1/orders"); // spend the initial burst
        var ok = 0;
        for (var second = 0; second < 180; second++)
        {
            api.Clock.Advance(TimeSpan.FromSeconds(1));
            ok += (await api.SendMany(4, "GET", "/v1/orders")).Ok; // offering 240/min
        }
        Assert.Equal(300, ok); // 3 minutes at 100/min
    }

    [Fact]
    public async Task Unauthenticated_requests_share_one_bucket_and_cannot_claim_an_org()
    {
        using var api = new TestApi();
        await api.SendMany(30, "GET", "/v1/orders", org: null);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.Send("GET", "/v1/orders", org: null, orgHeader: "org_globex")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Send("GET", "/v1/orders")).StatusCode);
    }

    [Fact]
    public async Task Requests_that_match_no_route_still_count()
    {
        using var api = new TestApi();
        await api.SendMany(100, "GET", "/nope");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.Send("GET", "/v1/orders")).StatusCode);
    }

    [Fact]
    public async Task Exempt_routes_are_never_limited()
    {
        using var api = new TestApi();
        Assert.Equal((50, 0), await api.SendMany(50, "GET", "/healthz", org: null));
    }

    [Fact]
    public async Task Shadow_mode_logs_what_it_would_block_but_lets_it_through()
    {
        using var api = new TestApi(config => config["tiers"]!["standard"]!["mode"] = "shadow");
        Assert.Equal((102, 0), await api.SendMany(102, "GET", "/v1/orders"));
        var warnings = api.Logs.GetSnapshot().Where(r => r.Level == LogLevel.Warning && r.Message.StartsWith("Rate limited")).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("org_acme on org-total", warnings[0].Message);

        // Rehearsing one tier must not switch off protection for another.
        Assert.Equal((500, 1), await api.SendMany(501, "GET", "/v1/orders", "globex"));
    }

    private sealed class BrokenStore : IBucketStore
    {
        public ValueTask<Decision> ConsumeAsync(IReadOnlyList<LimitCheck> checks, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store down");
    }

    [Fact]
    public async Task Failing_store_lets_requests_through()
    {
        using var api = new TestApi(configureServices: s => s.AddSingleton<IBucketStore, BrokenStore>());
        Assert.Equal(HttpStatusCode.OK, (await api.Send("GET", "/v1/orders")).StatusCode);
    }

    [Fact]
    public async Task Config_edits_apply_live_and_a_broken_edit_keeps_the_last_good_config()
    {
        using var api = new TestApi();
        Assert.Equal((5, 1), await api.SendMany(6, "POST", "/v1/exports"));

        api.WriteConfig(config => config["endpoints"]![0]!["limits"]!["standard"]!["perMinute"] = 600);
        api.Clock.Advance(RateLimitConfigSource.PollInterval); // refills 20 at the new rate
        Assert.Equal((20, 1), await api.SendMany(21, "POST", "/v1/exports"));

        api.WriteConfig("{ not json");
        api.Clock.Advance(RateLimitConfigSource.PollInterval);
        Assert.Equal(1, api.Logs.GetSnapshot().Count(r => r.Level == LogLevel.Error));
        Assert.Equal(HttpStatusCode.Accepted, (await api.Send("POST", "/v1/exports", "globex")).StatusCode);
    }

    [Fact]
    public void Api_refuses_to_start_when_a_limit_names_a_route_that_does_not_exist()
    {
        using var api = new TestApi(config => config["endpoints"]![0]!["route"] = "/v1/export");
        var error = Assert.ThrowsAny<Exception>(() => api.Services);
        Assert.Contains("the API has no route \"POST /v1/export\"", error.ToString());
    }

    private static readonly HashSet<string> Routes = ["POST /v1/exports", "GET /healthz"];

    [Fact]
    public void Invalid_limits_are_all_reported_together()
    {
        var config = TestApi.ShippedConfig();
        config["tiers"]!["standard"]!["write"]!["perMinute"] = 100;
        config["tiers"]!["premium"]!["total"]!["burst"] = 0;
        config["tiers"]!["anonymous"]!["maxConcurrentWrites"] = 0;
        config["tiers"]!["standard"]!["maxConcurrent"] = 5;
        config["orgs"]!["org_x"] = new JsonObject { ["tier"] = "gold" };
        config["endpoints"]![0]!["limits"]!.AsObject().Remove("premium");

        var message = Assert.Throws<JsonException>(() => RateLimitConfig.Parse(config.ToJsonString(), Routes)).Message;

        Assert.Contains("tiers.standard: write.perMinute must be lower", message);
        Assert.Contains("tiers.premium.total.burst", message);
        Assert.Contains("tiers.anonymous.maxConcurrentWrites", message);
        Assert.Contains("tiers.standard: maxConcurrentWrites must be lower", message);
        Assert.Contains("\"gold\"", message);
        Assert.Contains("must define \"premium\"", message);
    }

    [Fact]
    public void Misspelled_setting_is_rejected()
    {
        var config = TestApi.ShippedConfig();
        config["tiers"]!["premium"]!["total"]!["bursst"] = 5;
        var message = Assert.Throws<JsonException>(() => RateLimitConfig.Parse(config.ToJsonString(), Routes)).Message;
        Assert.Contains("bursst", message);
    }
}
