using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using OpsAgent.AgentApi;
using OpsAgent.Api;
using OpsAgent.McpServer;
using OpsAgent.Shared;

namespace OpsAgent.Tests;

// The real services, connected to each other in memory: no Azure, no network, no cost.

public sealed class ApiFactory(Dictionary<string, string>? settings = null) : WebApplicationFactory<ApiMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development").UseSetting("Logging:LogLevel:Default", "Warning");
        foreach (var (key, value) in settings ?? []) builder.UseSetting(key, value);
    }

    public async Task<List<AuditEntry>> AuditAsync() => (await CreateClient().GetFromJsonAsync<List<AuditEntry>>("/api/audit", Platform.Json))!;
}

public sealed class McpFactory(ApiFactory api, bool entra = false) : WebApplicationFactory<McpServerMarker>
{
    public const string ClientId = "11111111-1111-1111-1111-111111111111";
    public const string Issuer = "https://login.microsoftonline.com/test-tenant/v2.0";
    private static readonly SymmetricSecurityKey Key = new(new byte[64]);

    public HeaderRecorder Recorder { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development").UseSetting("Logging:LogLevel:Default", "Warning").UseSetting("Api:BaseUrl", "http://localhost");
        if (entra)
            builder.UseSetting("Auth:Mode", "Entra").UseSetting("Auth:TenantId", "test-tenant").UseSetting("Auth:ClientId", ClientId)
                .UseSetting("AllowedHosts", "*").UseSetting("Mcp:PublicUrl", "https://mcp.example.com/mcp").UseSetting("Mcp:ApplicationIdUri", "api://test-tenant/mcp");
        builder.ConfigureTestServices(s =>
        {
            s.AddHttpClient<KnowledgeApi>().ConfigurePrimaryHttpMessageHandler(() => { Recorder.InnerHandler ??= api.Server.CreateHandler(); return Recorder; });
            // Trust a test key instead of downloading Microsoft's. Everything else is checked as in production.
            if (entra)
                s.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.ConfigurationManager = null;
                    o.Configuration = new OpenIdConnectConfiguration();
                    o.TokenValidationParameters.IssuerSigningKey = Key;
                });
        });
    }

    public static string Token(string[]? roles = null, string? scopes = null, string? name = null, string audience = ClientId, string issuer = Issuer, DateTime? expires = null)
    {
        var claims = new List<Claim> { new("oid", name ?? "app-1") };
        if (scopes is not null) claims.Add(new("scp", scopes));
        if (name is not null) claims.Add(new("preferred_username", name));
        claims.AddRange((roles ?? []).Select(r => new Claim("roles", r)));
        var until = expires ?? DateTime.UtcNow.AddMinutes(10);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims), Audience = audience, Issuer = issuer, NotBefore = until.AddMinutes(-60), IssuedAt = until.AddMinutes(-60), Expires = until,
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });
    }

    public async Task<McpClient> ConnectAsync(string? token = null)
    {
        var http = CreateClient();
        if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http));
    }
}

/// <summary>Remembers what the MCP server sent to the Web API.</summary>
public sealed class HeaderRecorder : DelegatingHandler
{
    public List<string?> Authorization { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Authorization.Add(request.Headers.Authorization?.ToString());
        return base.SendAsync(request, ct);
    }
}

public sealed class AgentFactory(McpFactory? mcp, IJsonStore? store = null, IChatClient? model = null, Dictionary<string, string>? settings = null) : WebApplicationFactory<AgentMarker>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development").UseSetting("Logging:LogLevel:Default", "Warning").UseSetting("Mcp:Url", "http://localhost/mcp");
        foreach (var (key, value) in settings ?? []) builder.UseSetting(key, value);
        builder.ConfigureTestServices(s =>
        {
            if (mcp is not null) s.AddHttpClient(McpToolSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(mcp.Server.CreateHandler);
            if (store is not null) s.AddSingleton(store);
            if (model is not null) s.AddSingleton(model);
        });
    }

    public AgentClient ClientFor(string user, bool supervisor = false)
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Add("X-OpsAgent-Request", "1");
        http.DefaultRequestHeaders.Add("X-Dev-User", user);
        http.DefaultRequestHeaders.Add("X-Dev-Roles", supervisor ? AppRoles.Supervisor : "none");
        return new AgentClient(http);
    }
}

public sealed record RunResult(RunView Final, IReadOnlyList<(string Type, JsonElement Data)> Events)
{
    public ToolStep Waiting => Final.Steps.Single(s => s.Status == StepStatus.AwaitingApproval);
}

public sealed class AgentClient(HttpClient http)
{
    public HttpClient Http => http;

    public async Task<RunResult> AskAsync(string question, string? previousRunId = null, AgentLevel? level = null) =>
        await ReadAsync(await http.PostAsJsonAsync("/api/runs", new { question, previousRunId, level = level?.ToString() }));

    public Task<HttpResponseMessage> DecideRawAsync(string runId, string callId, bool approve, string? reason = null) =>
        http.PostAsJsonAsync($"/api/runs/{runId}/decisions", new { callId, approve, reason });

    public async Task<RunResult> DecideAsync(RunResult run, bool approve, string? reason = null) =>
        await ReadAsync(await DecideRawAsync(run.Final.Id, run.Waiting.CallId, approve, reason));

    public static async Task<RunResult> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await (response.IsSuccessStatusCode ? Task.FromResult("") : response.Content.ReadAsStringAsync()));
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var events = new List<(string, JsonElement)>();
        await foreach (var e in SseParser.Create(await response.Content.ReadAsStreamAsync()).EnumerateAsync())
            events.Add((e.EventType, JsonDocument.Parse(e.Data).RootElement));
        Assert.Equal("done", events[^1].Item1);
        return new RunResult(events[^1].Item2.Deserialize<RunView>(Platform.Json)!, events);
    }
}

/// <summary>A model that says exactly what the test tells it to.</summary>
public sealed class ScriptedModel(params Func<IReadOnlyList<ChatMessage>, AIContent[]>[] turns) : IChatClient
{
    private int _turn;
    public List<IReadOnlyList<ChatMessage>> Seen { get; } = [];
    public List<int> ToolsOffered { get; } = [];

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        var all = messages.ToList();
        Seen.Add(all);
        ToolsOffered.Add(options?.Tools?.Count ?? 0);
        yield return new ChatResponseUpdate(ChatRole.Assistant, turns[Math.Min(_turn++, turns.Length - 1)](all));
    }

    public static FunctionCallContent Call(string tool, object arguments, string? id = null) => new(id ?? $"call_{Guid.NewGuid():N}", tool,
        JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value));

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
    public object? GetService(Type t, object? k = null) => null;
    public void Dispose() { }
}

public static class Approval
{
    public static JsonObject Meta(string key = "key-12345678") => new()
    {
        [ActionMeta.IdempotencyKey] = key, [ActionMeta.RequestedBy] = "alice", [ActionMeta.ApprovedBy] = "sam", [ActionMeta.ApprovalId] = "run/1",
    };
}
