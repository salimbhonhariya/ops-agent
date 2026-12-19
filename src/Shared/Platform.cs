using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace OpsAgent.Shared;

public enum AuthMode { Entra, EasyAuth, Development }

public sealed class AuthSettings
{
    /// <summary>Secure by default: the development shortcut has to be asked for.</summary>
    public AuthMode Mode { get; set; } = AuthMode.Entra;
    public string? TenantId { get; set; }

    /// <summary>Client ID of this service's own app registration. It's the audience of v2 tokens.</summary>
    public string? ClientId { get; set; }
}

public sealed class StorageSettings
{
    /// <summary>Azure: an HTTPS endpoint, used with a managed identity.</summary>
    public string? BlobEndpoint { get; set; }

    /// <summary>Local only: the storage emulator's shortcut connection string.</summary>
    public string? EmulatorConnectionString { get; set; }
    public string Container { get; set; } = "state";
}

public static class Platform
{
    public static JsonSerializerOptions Json { get; } = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>
    /// One credential for every Azure service: the managed identity in Azure (AZURE_CLIENT_ID
    /// says which), or your own 'az login' on a developer machine. There are no keys anywhere.
    /// </summary>
    public static TokenCredential CreateCredential(IConfiguration config, IHostEnvironment env) =>
        env.IsDevelopment()
            ? new DefaultAzureCredential()
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(Required(config, "AZURE_CLIENT_ID")));

    public static string Required(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } value ? value : throw new InvalidOperationException($"{key} must be set.");

    public static void AddPlatform(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton(_ => CreateCredential(builder.Configuration, builder.Environment));
        if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
            builder.Services.AddOpenTelemetry().UseAzureMonitor();
    }

    public static void AddJsonStore(this IHostApplicationBuilder builder, JsonSerializerOptions json)
    {
        var settings = builder.Configuration.GetSection("Storage").Get<StorageSettings>() ?? new();
        if (settings.BlobEndpoint is { Length: > 0 } endpoint)
            builder.Services.AddSingleton<IJsonStore>(sp => new BlobJsonStore(
                new BlobContainerClient(new Uri(new Uri(endpoint), settings.Container), sp.GetRequiredService<TokenCredential>()), json));
        else if (!builder.Environment.IsDevelopment())
            throw new InvalidOperationException("Storage:BlobEndpoint must be set outside Development.");
        else if (settings.EmulatorConnectionString is { Length: > 0 } emulator)
            builder.Services.AddSingleton<IJsonStore>(_ =>
            {
                var container = new BlobContainerClient(emulator, settings.Container);
                container.CreateIfNotExists();
                return new BlobJsonStore(container, json);
            });
        else builder.Services.AddSingleton<IJsonStore>(new InMemoryJsonStore(json));
    }

    public static AuthSettings ReadAuth(this IHostApplicationBuilder builder)
    {
        var auth = builder.Configuration.GetSection("Auth").Get<AuthSettings>() ?? new();
        if (auth.Mode == AuthMode.Development && !builder.Environment.IsDevelopment())
            throw new InvalidOperationException("Auth:Mode=Development is only allowed in the Development environment.");
        return auth;
    }

    /// <summary>Validates Entra ID v2 access tokens, or signs in a stand-in user during development.</summary>
    public static AuthenticationBuilder AddTokenAuth(this IHostApplicationBuilder builder, AuthSettings auth, params string[] developmentRoles)
    {
        if (auth.Mode == AuthMode.Development) return builder.AddDevelopmentAuth(developmentRoles);

        var tenant = auth.TenantId is { Length: > 0 } t ? t : throw new InvalidOperationException("Auth:TenantId must be set.");
        var client = auth.ClientId is { Length: > 0 } c ? c : throw new InvalidOperationException("Auth:ClientId must be set.");
        var authority = $"https://login.microsoftonline.com/{tenant}/v2.0";
        return builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.Authority = authority;
            o.MapInboundClaims = false; // keep the short names: roles, scp, oid
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = authority,
                ValidAudience = client,
                RoleClaimType = "roles",
                NameClaimType = "name",
            };
        });
    }

    public static AuthenticationBuilder AddDevelopmentAuth(this IHostApplicationBuilder builder, params string[] roles) =>
        builder.Services.AddAuthentication(DevelopmentAuthHandler.SchemeName)
            .AddScheme<DevelopmentAuthOptions, DevelopmentAuthHandler>(DevelopmentAuthHandler.SchemeName, o => o.Roles = roles);

    public static void MapHealth(this IEndpointRouteBuilder app, Func<HttpContext, Task> ready)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/readyz", async (HttpContext http, ILoggerFactory logs) =>
        {
            try { await ready(http); return Results.Ok(new { status = "ready" }); }
            catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
            {
                logs.CreateLogger("Readiness").LogWarning(ex, "Not ready");
                return Results.Json(new { status = "not ready" }, statusCode: 503);
            }
        }).AllowAnonymous().ExcludeFromDescription();
    }
}

public sealed class DevelopmentAuthOptions : AuthenticationSchemeOptions { public string[] Roles { get; set; } = []; }

/// <summary>Development only. X-Dev-User and X-Dev-Roles switch identity, to try permissions out.</summary>
public sealed class DevelopmentAuthHandler(IOptionsMonitor<DevelopmentAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<DevelopmentAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "Development";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var user = Request.Headers["X-Dev-User"].ToString() is { Length: > 0 and <= 40 } u ? u : "dev-user";
        var roles = Request.Headers.TryGetValue("X-Dev-Roles", out var r)
            ? r.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Options.Roles;
        var claims = new List<Claim> { new("oid", user), new("name", user) };
        claims.AddRange(roles.Select(role => new Claim("roles", role)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName, "name", "roles"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

/// <summary>Adds an Entra ID token for the next service. Tokens received from callers are never passed on.</summary>
public sealed class BearerTokenHandler(TokenCredential credential, string scope) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Azure.Identity caches the token and refreshes it before it expires.
        var token = await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await base.SendAsync(request, cancellationToken);
    }
}
