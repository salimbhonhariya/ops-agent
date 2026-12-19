using System.Text.Json;
using System.Text.Json.Nodes;
using OpsAgent.Shared;

namespace OpsAgent.AgentApi;

public sealed record AutopilotSettings(bool Enabled, string? ChangedBy, DateTimeOffset? ChangedAt);
public sealed record ClaimLink(string RunId);
public sealed record ConductorOverview(AutopilotSettings Autopilot, ClaimLimits Limits, IReadOnlyList<ClaimSummary> Claims, IReadOnlyList<RunView> Runs);

/// <summary>Starts the Conductor for new claims, so that nobody has to ask for each one.</summary>
public sealed partial class AgentService
{
    private const string AutopilotKey = "conductor/autopilot";
    private const int MaxStartsPerScan = 5;
    public static readonly AgentUser AutopilotUser = new("autopilot", "Autopilot", IsSupervisor: true);

    private static string LinkKey(string claimId) => $"cases/{claimId}";

    public async Task<AutopilotSettings> GetAutopilotAsync(CancellationToken ct) =>
        (await store.GetAsync<AutopilotSettings>(AutopilotKey, ct))?.Value ?? new AutopilotSettings(false, null, null);

    public async Task<AutopilotSettings> SetAutopilotAsync(AgentUser user, bool enabled, CancellationToken ct)
    {
        var settings = new AutopilotSettings(enabled, user.Name, clock.GetUtcNow());
        await store.PutAsync(AutopilotKey, settings, (await store.GetAsync<AutopilotSettings>(AutopilotKey, ct))?.ETag, ct);
        logger.LogInformation("AUTOPILOT enabled={Enabled} by={By}", enabled, user.Id);
        return settings;
    }

    public async Task<ClaimList> GetClaimsAsync(CancellationToken ct)
    {
        var (ok, result) = await CallToolAsync((await tools.GetToolsAsync(ct)).ToDictionary(t => t.Name), "list_claims", new { }, null, ct);
        return ok ? JsonSerializer.Deserialize<ClaimList>(result, Platform.Json)! : throw new AgentRejectedException(502, "The claims could not be loaded.");
    }

    public async Task<ConductorOverview> GetOverviewAsync(CancellationToken ct)
    {
        var claims = await GetClaimsAsync(ct);
        var ids = new HashSet<string>();
        await foreach (var key in store.ListAsync("cases/", ct))
            if (await store.GetAsync<ClaimLink>(key, ct) is { Value: var link }) ids.Add(link.RunId);
        var runs = new List<RunView>();
        foreach (var id in ids.OrderDescending().Take(50)) // IDs start with the time, so this is newest first
            if (await store.GetAsync<AgentRun>(AgentRun.Key(id), ct) is { Value: var run }) runs.Add(RunView.From(run));
        return new ConductorOverview(await GetAutopilotAsync(ct), claims.Limits, claims.Claims, runs);
    }

    /// <summary>Starts a run for every new claim that has none, and continues runs whose server stopped.</summary>
    public async Task<int> ProcessNewClaimsAsync(AgentUser user, bool retryFailed, CancellationToken ct)
    {
        var started = 0;
        foreach (var claim in (await GetClaimsAsync(ct)).Claims.Where(c => c.Status == ClaimStatus.New))
        {
            if (started == MaxStartsPerScan) break;
            var link = await store.GetAsync<ClaimLink>(LinkKey(claim.ClaimId), ct);
            var run = link is null ? null : await store.GetAsync<AgentRun>(AgentRun.Key(link.Value.RunId), ct);
            if (run is not null && IsStuck(run.Value))
            {
                try { Launch(run.Value, await SaveAsync(run.Value, run.ETag, ct)); started++; }
                catch (StoreConflictException) { } // another replica took it
            }
            else if (run is null || (retryFailed && run.Value.Cases.FirstOrDefault(c => c.ClaimId == claim.ClaimId)?.Status == CaseStatus.Failed))
            {
                await StartAsync(user, $"Process claim {claim.ClaimId}", AgentLevel.Conductor, null, ct);
                started++;
            }
        }
        return started;
    }

    public async Task<JsonElement> SubmitClaimAsync(AgentUser user, SubmitClaimRequest request, CancellationToken ct)
    {
        // The person filled in this form, so they're the one who asked and the one who approved.
        var id = Guid.NewGuid().ToString("N");
        var meta = new JsonObject { [ActionMeta.IdempotencyKey] = id, [ActionMeta.RequestedBy] = user.Name, [ActionMeta.ApprovedBy] = user.Name, [ActionMeta.ApprovalId] = $"form/{id}" };
        var arguments = JsonSerializer.SerializeToElement(request, Platform.Json);
        var (ok, result) = await CallToolAsync((await tools.GetToolsAsync(ct)).ToDictionary(t => t.Name), "submit_claim", arguments, meta, ct);
        var json = JsonDocument.Parse(result).RootElement;
        return ok ? json : throw new AgentRejectedException(400, json.GetProperty("error").GetString()!);
    }

    /// <summary>Links a claim to a run. False when another run is still working on it or waits for a person.</summary>
    private async Task<bool> TakeClaimAsync(string claimId, string runId, CancellationToken ct)
    {
        var link = await store.GetAsync<ClaimLink>(LinkKey(claimId), ct);
        if (link is not null && link.Value.RunId != runId && await store.GetAsync<AgentRun>(AgentRun.Key(link.Value.RunId), ct) is { Value: var other }
            && other.Cases.Any(c => c.ClaimId == claimId && c.IsOpen) && other.Status is RunStatus.Running or RunStatus.AwaitingApproval) return false;
        try { await store.PutAsync(LinkKey(claimId), new ClaimLink(runId), link?.ETag, ct); return true; }
        catch (StoreConflictException) { return false; }
    }
}

/// <summary>Looks for new claims while Autopilot is on. Every replica may run this: a claim can only be taken once.</summary>
public sealed class AutopilotWorker(AgentService agent, AgentOptions options, ILogger<AutopilotWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Agent.AutopilotSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if ((await agent.GetAutopilotAsync(stoppingToken)).Enabled)
                    await agent.ProcessNewClaimsAsync(AgentService.AutopilotUser, retryFailed: false, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogError(ex, "Autopilot could not look for new claims"); }
        }
    }
}
