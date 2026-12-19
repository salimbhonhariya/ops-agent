using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using Azure.Core;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.AI;
using OpsAgent.AgentApi;
using OpsAgent.Shared;

var builder = WebApplication.CreateBuilder(args);
// Nothing needs a secret today. If you add one later, put it in Key Vault: "Section--Name" becomes "Section:Name".
if (builder.Configuration["KeyVault:Uri"] is { Length: > 0 } vault)
    builder.Configuration.AddAzureKeyVault(new Uri(vault), Platform.CreateCredential(builder.Configuration, builder.Environment), new AzureKeyVaultConfigurationOptions());

var options = builder.Configuration.Get<AgentOptions>() ?? new();
var auth = builder.ReadAuth();
StartupChecks.Validate(options, auth, builder.Environment);

builder.AddPlatform();
builder.AddJsonStore(AgentRun.Json);
if (auth.Mode == AuthMode.Development) builder.AddDevelopmentAuth(AppRoles.Supervisor);
else builder.Services.AddAuthentication(EasyAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, EasyAuthHandler>(EasyAuthHandler.SchemeName, null);
builder.Services.AddAuthorization();
builder.Services.AddSingleton(options).AddSingleton(TimeProvider.System).AddSingleton<McpToolSource>().AddSingleton<AgentService>().AddHostedService<AutopilotWorker>();
builder.Services.AddHttpClient(McpToolSource.HttpClientName);
builder.Services.AddSingleton<IChatClient>(sp => options.Ai.Provider == AiProvider.Demo
    ? new DemoChatClient() : Models.CreateAzure(options.Ai, sp.GetRequiredService<TokenCredential>()));
builder.Services.ConfigureHttpJsonOptions(o => Platform.Configure(o.SerializerOptions));
builder.Services.AddProblemDetails();
// Answer a malformed request with 400 in every environment. In Development, .NET 10 would throw instead.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
builder.Services.AddRateLimiter(limiter =>
{
    limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    limiter.AddPolicy("runs", http => RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirst("oid")?.Value ?? "none",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = options.Agent.RunsPerMinute, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (http, next) =>
{
    var headers = http.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    // Not "no-referrer": built-in auth rejects changes (403) when the browser leaves out the Referer.
    headers["Referrer-Policy"] = "same-origin";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapHealth(http => http.RequestServices.GetRequiredService<IJsonStore>().CheckAsync(http.RequestAborted));

var api = app.MapGroup("/api").RequireAuthorization();
api.AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    // Built-in auth uses cookies, so another website could otherwise send requests as the user. Browsers won't let it add this header.
    if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey("X-OpsAgent-Request"))
        return Results.Problem("The X-OpsAgent-Request header is required.", statusCode: 400);
    try { return await next(context); }
    catch (AgentRejectedException ex) { return Results.Problem(ex.Message, statusCode: ex.Status); }
});

api.MapGet("/config", (HttpContext http) =>
{
    var user = AgentUser.From(http.User);
    return new { user = user.Name, isSupervisor = user.IsSupervisor, demoMode = options.Ai.Provider == AiProvider.Demo, transport = options.Mcp.Transport, allowSelfApproval = options.Agent.AllowSelfApproval };
});

api.MapGet("/tools", async (McpToolSource tools, ILogger<Program> logger, CancellationToken ct) =>
{
    try
    {
        return Results.Ok((await tools.GetToolsAsync(ct)).Select(t => new { t.Name, Title = t.Title ?? t.Name, t.Description, NeedsApproval = McpToolSource.NeedsApproval(t) }));
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
        logger.LogError(ex, "Could not list the MCP tools");
        return Results.Problem("The tool server could not be reached.", statusCode: 502);
    }
});

api.MapPost("/runs", async (RunRequest request, HttpContext http, AgentService agent, CancellationToken ct) =>
{
    var question = request.Question?.Trim() ?? "";
    if (question.Length is 0 or > 4000) return Results.Problem("The question must be 1 to 4000 characters.", statusCode: 400);
    var level = request.Level ?? AgentLevel.Agent;
    if (!Enum.IsDefined(level)) return Results.Problem("The level must be Deterministic, Copilot, Agent or Conductor.", statusCode: 400);
    return Stream(await agent.StartAsync(AgentUser.From(http.User), question, level, request.PreviousRunId, ct));
}).RequireRateLimiting("runs");

api.MapGet("/runs/{id}", async (string id, HttpContext http, AgentService agent, CancellationToken ct) =>
    RunView.From((await agent.GetAsync(AgentUser.From(http.User), id, ct)).Value));

api.MapGet("/approvals", async (HttpContext http, AgentService agent, CancellationToken ct) =>
    AgentUser.From(http.User).IsSupervisor ? Results.Ok(await agent.GetWaitingAsync(ct)) : Results.Problem("Only supervisors can see this list.", statusCode: 403));

api.MapPost("/runs/{id}/decisions", async (string id, ApprovalDecision request, HttpContext http, AgentService agent, CancellationToken ct) =>
{
    if (request.Reason?.Length > 500) return Results.Problem("The reason can be up to 500 characters.", statusCode: 400);
    var user = AgentUser.From(http.User);
    var events = await agent.DecideAsync(user, id, request.CallId ?? "", request.Approve, string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(), ct);
    return events is not null ? Stream(events) : Results.Ok(RunView.From((await agent.GetAsync(user, id, ct)).Value));
});

api.MapPost("/runs/{id}/resume", async (string id, HttpContext http, AgentService agent, CancellationToken ct) =>
    Stream(await agent.ResumeAsync(AgentUser.From(http.User), id, ct)));

api.MapGet("/claims", (AgentService agent, CancellationToken ct) => agent.GetClaimsAsync(ct));

// Governing the Conductor is for supervisors only.
var conductor = api.MapGroup("/conductor").AddEndpointFilter(async (context, next) => AgentUser.From(context.HttpContext.User).IsSupervisor
    ? await next(context) : Results.Problem("Only supervisors can use the Conductor.", statusCode: 403));
conductor.MapGet("", (AgentService agent, CancellationToken ct) => agent.GetOverviewAsync(ct));
conductor.MapPost("/autopilot", (AutopilotRequest request, HttpContext http, AgentService agent, CancellationToken ct) => agent.SetAutopilotAsync(AgentUser.From(http.User), request.Enabled, ct));
conductor.MapPost("/process", async (HttpContext http, AgentService agent, CancellationToken ct) =>
    new { started = await agent.ProcessNewClaimsAsync(AgentUser.From(http.User), retryFailed: true, ct) }).RequireRateLimiting("runs");
conductor.MapPost("/claims", (SubmitClaimRequest request, HttpContext http, AgentService agent, CancellationToken ct) => agent.SubmitClaimAsync(AgentUser.From(http.User), request, ct)).RequireRateLimiting("runs");

api.MapFallback(() => Results.Problem("No such API endpoint.", statusCode: 404));
app.MapFallbackToFile("index.html");
app.Run();

static IResult Stream(ChannelReader<AgentEvent> events) => TypedResults.ServerSentEvents(Read(events));

static async IAsyncEnumerable<SseItem<string>> Read(ChannelReader<AgentEvent> events, [EnumeratorCancellation] CancellationToken ct = default)
{
    await foreach (var e in events.ReadAllAsync(ct)) yield return new SseItem<string>(e.Json, e.Type);
}

namespace OpsAgent.AgentApi
{
    public sealed record RunRequest(string? Question, string? PreviousRunId, AgentLevel? Level);
    public sealed record ApprovalDecision(string? CallId, bool Approve, string? Reason);
    public sealed record AutopilotRequest(bool Enabled);
    public sealed class AgentMarker;

    /// <summary>Stops a deployment from starting with development shortcuts or missing settings.</summary>
    internal static class StartupChecks
    {
        public static void Validate(AgentOptions o, AuthSettings auth, IHostEnvironment env)
        {
            var problems = new List<string>();
            if (o.Ai.Provider == AiProvider.AzureOpenAI && string.IsNullOrEmpty(o.Ai.Endpoint)) problems.Add("Ai:Endpoint must be set");
            if (o.Mcp.Transport == McpTransport.Http && !Uri.TryCreate(o.Mcp.Url, UriKind.Absolute, out _)) problems.Add("Mcp:Url must be set");
            if (o.Mcp.Transport == McpTransport.Stdio && o.Mcp.Arguments.Length == 0) problems.Add("Mcp:Arguments must be set");
            if (!env.IsDevelopment())
            {
                if (auth.Mode != AuthMode.EasyAuth) problems.Add("Auth:Mode must be EasyAuth");
                if (o.Ai.Provider != AiProvider.AzureOpenAI) problems.Add("Ai:Provider must be AzureOpenAI");
                if (o.Mcp.Transport != McpTransport.Http || o.Mcp.Url?.StartsWith("https://") != true || string.IsNullOrEmpty(o.Mcp.Scope)) problems.Add("Mcp must use HTTPS with a scope");
            }
            if (problems.Count > 0) throw new InvalidOperationException($"Configuration problems: {string.Join("; ", problems)}.");
        }
    }
}
