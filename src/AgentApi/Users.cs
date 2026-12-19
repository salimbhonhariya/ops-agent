using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OpsAgent.Shared;

namespace OpsAgent.AgentApi;

public sealed record AgentUser(string Id, string Name, bool IsSupervisor)
{
    public static AgentUser From(ClaimsPrincipal p) => new(
        p.FindFirstValue("oid") ?? throw new InvalidOperationException("The user has no ID."),
        p.FindFirstValue("preferred_username") ?? p.FindFirstValue("name") ?? "Unknown user",
        p.IsInRole(AppRoles.Supervisor));
}

/// <summary>
/// Reads the identity that Container Apps built-in authentication puts in
/// X-MS-CLIENT-PRINCIPAL. The platform removes that header from outside requests, so it
/// can be trusted only while built-in auth is on and ingress is the only way in.
/// </summary>
public sealed class EasyAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "EasyAuth";
    private sealed record Principal(List<PrincipalClaim>? Claims);
    private sealed record PrincipalClaim(string Typ, string Val);

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-MS-CLIENT-PRINCIPAL", out var header)) return Task.FromResult(AuthenticateResult.NoResult());
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(header.ToString()));
            var claims = (JsonSerializer.Deserialize<Principal>(json, JsonSerializerOptions.Web)?.Claims ?? [])
                .Select(c => new Claim(ShortName(c.Typ), c.Val)).ToList();
            if (claims.All(c => c.Type != "oid")) return Task.FromResult(AuthenticateResult.Fail("No user ID."));
            var user = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName, "name", "roles"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, SchemeName)));
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return Task.FromResult(AuthenticateResult.Fail("Unreadable identity.")); }
    }

    private static string ShortName(string type) => type switch
    {
        "http://schemas.microsoft.com/identity/claims/objectidentifier" => "oid",
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/role" => "roles",
        _ => type,
    };
}
