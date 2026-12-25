#:property PublishAot=false
// Replays the incident in miniature: one org floods, others work normally.
// Start the API first, then: dotnet run scripts/incident-demo.cs
using System.Net;

using var http = new HttpClient { BaseAddress = new Uri(args.FirstOrDefault() ?? "http://localhost:3000") };

var rejected = await Send("acme", "POST", 300);
await Send("acme", "GET", 50);
await Send("globex", "GET", 200);

if (rejected is not null)
{
    Console.WriteLine($"\nWhat the noisy client sees (Retry-After: {rejected.Headers.RetryAfter}):");
    Console.WriteLine(await rejected.Content.ReadAsStringAsync());
}

async Task<HttpResponseMessage?> Send(string org, string method, int count)
{
    var responses = await Task.WhenAll(Enumerable.Range(0, count).Select(_ =>
    {
        var request = new HttpRequestMessage(new HttpMethod(method), "/v1/orders");
        request.Headers.Add("X-Api-Key", $"demo-key-{org}");
        return http.SendAsync(request);
    }));
    var limited = responses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests).ToList();
    var ok = responses.Count(r => r.IsSuccessStatusCode);
    Console.WriteLine($"{org,-7} {method,-4} x{count,-4} {ok,3} ok  {limited.Count,3} limited");
    return limited.LastOrDefault();
}
