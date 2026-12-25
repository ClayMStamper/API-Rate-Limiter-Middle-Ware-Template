using ApiRateLimiter;
using ApiRateLimiter.RateLimiting;
using Microsoft.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);
builder.Services
    .AddAuthentication(ApiKeyAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthentication>(ApiKeyAuthentication.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddApiRateLimiting();

var app = builder.Build();
app.UseAuthentication();
app.UseApiRateLimiting();
app.UseAuthorization();

app.MapGet("/healthz", () => new { ok = true });

// The routes below know nothing about rate limiting.
var v1 = app.MapGroup("/v1").RequireAuthorization();
v1.MapGet("/orders", () => new { orders = Array.Empty<string>() });
v1.MapPost("/orders", () => Results.Created("/v1/orders/1", new { id = "1" }));
v1.MapPut("/orders/{id}", (string id) => new { id });
v1.MapDelete("/orders/{id}", (string id) => Results.NoContent());
v1.MapPost("/exports", () => Results.Accepted(value: new { id = "1" }));

app.Run();
