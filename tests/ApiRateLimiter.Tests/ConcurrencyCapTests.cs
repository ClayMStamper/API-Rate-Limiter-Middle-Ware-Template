using System.Net;
using System.Text.Json.Nodes;

namespace ApiRateLimiter.Tests;

public class ConcurrencyCapTests
{
    private const int Cap = 3;

    private static void UseSmallCap(JsonNode config)
    {
        config["tiers"]!["standard"]!["maxConcurrent"] = Cap;
        config["tiers"]!["standard"]!["maxConcurrentWrites"] = Cap - 1;
    }

    /// <summary>
    /// Fills every seat with slow reports. The test clock is frozen, so none can
    /// finish; the first to complete must be the one that was refused.
    /// </summary>
    private static async Task<(HttpResponseMessage Refused, List<Task<HttpResponseMessage>> Running)> FillSeats(
        TestApi api, CancellationToken cancel = default, string method = "GET", string path = "/v1/reports")
    {
        _ = api.Server;
        var requests = Enumerable.Range(0, Cap + 1).Select(_ => api.Send(method, path, cancel: cancel)).ToList();
        var first = await Task.WhenAny(requests).WaitAsync(TimeSpan.FromSeconds(10));
        requests.Remove(first);
        return (await first, requests);
    }

    private static async Task WaitUntilAdmitted(TestApi api, string method = "GET")
    {
        for (var i = 0; i < 500; i++)
        {
            if ((await api.Send(method, "/v1/orders")).IsSuccessStatusCode) return;
            await Task.Delay(10);
        }
        Assert.Fail("No seat was released");
    }

    [Fact]
    public async Task Requests_over_the_cap_are_refused_until_running_ones_finish()
    {
        using var api = new TestApi(UseSmallCap);
        var (refused, running) = await FillSeats(api);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter!.Delta);
        Assert.Contains("org-concurrency", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.Send("GET", "/v1/orders")).StatusCode);
        // Same tier and so the same cap, but its own seats.
        Assert.Equal(HttpStatusCode.OK, (await api.Send("GET", "/v1/orders", "initech")).StatusCode);

        while (!Task.WhenAll(running).IsCompleted)
        {
            api.Clock.Advance(TimeSpan.FromSeconds(3));
            await Task.Delay(5);
        }
        Assert.All(running, r => Assert.True(r.Result.IsSuccessStatusCode));
        await WaitUntilAdmitted(api);
    }

    [Fact]
    public async Task Slow_writes_leave_seats_for_reads()
    {
        using var api = new TestApi(UseSmallCap);
        using var cancel = new CancellationTokenSource();
        await FillSeats(api, cancel.Token, "POST", "/v1/imports");
        Assert.Equal(HttpStatusCode.OK, (await api.Send("GET", "/v1/orders")).StatusCode);
        await cancel.CancelAsync();
        await WaitUntilAdmitted(api, "POST"); // The write seats come back too.
    }

    [Fact]
    public async Task Refused_writes_never_take_a_seat_reads_could_use()
    {
        using var api = new TestApi(UseSmallCap);
        using var cancel = new CancellationTokenSource();
        await FillSeats(api, cancel.Token, "POST", "/v1/imports");
        await FillSeats(api, cancel.Token); // Reads take whatever is left.

        // Both pools are now full. The write pool must be the one that answers.
        var response = await api.Send("POST", "/v1/orders");
        Assert.Contains("org-write-concurrency", await response.Content.ReadAsStringAsync());
        await cancel.CancelAsync();
    }

    [Fact]
    public async Task Disconnected_clients_give_their_seats_back()
    {
        using var api = new TestApi(UseSmallCap);
        using var cancel = new CancellationTokenSource();
        await FillSeats(api, cancel.Token);
        await cancel.CancelAsync();
        await WaitUntilAdmitted(api);
    }

    [Fact]
    public async Task Requests_refused_by_the_cap_spend_no_tokens()
    {
        using var api = new TestApi(config =>
        {
            UseSmallCap(config);
            config["tiers"]!["standard"]!["total"]!["burst"] = Cap + 1;
        });
        using var cancel = new CancellationTokenSource();
        await FillSeats(api, cancel.Token);
        for (var i = 0; i < 5; i++) await api.Send("GET", "/v1/orders");
        await cancel.CancelAsync();
        await WaitUntilAdmitted(api); // Uses the one token that should be left.
    }

    [Fact]
    public async Task Shadow_mode_does_not_enforce_the_cap()
    {
        using var api = new TestApi(config =>
        {
            UseSmallCap(config);
            config["tiers"]!["standard"]!["mode"] = "shadow";
        });
        using var cancel = new CancellationTokenSource();
        _ = api.Server;
        var reports = Enumerable.Range(0, Cap + 1).Select(_ => api.Send("GET", "/v1/reports", cancel: cancel.Token)).ToList();
        while (!api.Logs.GetSnapshot().Any(r => r.Message.Contains("org-concurrency"))) await Task.Delay(5);
        Assert.Equal(HttpStatusCode.OK, (await api.Send("GET", "/v1/orders")).StatusCode);
        await cancel.CancelAsync();
    }
}
