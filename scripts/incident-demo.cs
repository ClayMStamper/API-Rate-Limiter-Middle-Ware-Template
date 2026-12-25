#:property PublishAot=false
// Replays the incident in miniature: one org floods, others work normally.
// Start the API first, then: dotnet run scripts/incident-demo.cs
using System.Net;

using var http = new HttpClient { BaseAddress = new Uri(args.FirstOrDefault() ?? "http://localhost:3000") };

var rejected = await Send("acme", "POST", "/v1/orders", 300, parallel: 5);
await Send("acme", "GET", "/v1/orders", 50, parallel: 5);
await Send("globex", "GET", "/v1/orders", 200, parallel: 5);

Console.WriteLine("\nUnder the rate limit, but slow (3s each) and all at once:");
await Send("initech", "GET", "/v1/reports", 40, parallel: 40);

if (rejected is not null)
{
    Console.WriteLine($"\nWhat the noisy client sees (Retry-After: {rejected.Headers.RetryAfter}):");
    Console.WriteLine(await rejected.Content.ReadAsStringAsync());
}

async Task<HttpResponseMessage?> Send(string org, string method, string path, int count, int parallel)
{
    var responses = new System.Collections.Concurrent.ConcurrentBag<HttpResponseMessage>();
    var options = new ParallelOptions { MaxDegreeOfParallelism = parallel };
    await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (_, cancel) =>
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("X-Api-Key", $"demo-key-{org}");
        responses.Add(await http.SendAsync(request, cancel));
    });
    var limited = responses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
    var ok = responses.Count(r => r.IsSuccessStatusCode);
    Console.WriteLine($"{org,-7} {method,-4} {path,-11} x{count,-4} {ok,3} ok  {limited.Count,3} limited");
    return limited.LastOrDefault();
}
