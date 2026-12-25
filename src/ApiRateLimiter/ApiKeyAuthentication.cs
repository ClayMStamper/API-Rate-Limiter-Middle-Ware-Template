using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace ApiRateLimiter;

/// <summary>
/// Stand-in for real authentication. What matters is that the org id comes from
/// a verified credential, never from a header the client can set.
/// </summary>
public sealed class ApiKeyAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string OrgIdClaim = "org_id";

    private static readonly Dictionary<string, string> OrgsByKey = new()
    {
        ["demo-key-acme"] = "org_acme", // not in the config file: gets the default tier
        ["demo-key-globex"] = "org_globex", // premium
        ["demo-key-initech"] = "org_initech", // default tier with a custom write limit
    };

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!OrgsByKey.TryGetValue(Request.Headers["X-Api-Key"].ToString(), out var orgId))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
        var identity = new ClaimsIdentity([new Claim(OrgIdClaim, orgId)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
