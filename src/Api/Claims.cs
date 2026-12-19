using OpsAgent.Shared;

namespace OpsAgent.Api;

public sealed record StoredClaim(
    string ClaimId, string PolicyNumber, string Type, DateOnly LossDate, DateOnly ReportedDate, string Statement,
    IReadOnlyDictionary<string, string> Attachments, ClaimSettlement? Settlement = null)
{
    public ClaimStatus Status => Settlement?.Decision switch { ClaimDecision.Approved => ClaimStatus.Approved, ClaimDecision.Declined => ClaimStatus.Declined, _ => ClaimStatus.New };

    public ClaimSummary ToSummary() => new(ClaimId, PolicyNumber, Type, LossDate, ReportedDate, Status, Settlement is { Decision: ClaimDecision.Approved } s ? s.Amount : null);

    public ClaimDetails ToDetails() => new(ClaimId, PolicyNumber, Type, LossDate, ReportedDate, Statement, [.. Attachments.Keys], Status, Settlement,
        [new Source(ClaimId, $"Claim {ClaimId}", "Statement", $"{Type} on {LossDate:yyyy-MM-dd}, reported on {ReportedDate:yyyy-MM-dd}. {Statement}", "1")]);
}

/// <summary>How much was paid without a person on one day.</summary>
public sealed record DailyPayouts(Dictionary<string, decimal> Claims);

/// <summary>
/// Sample insurance claims and policies, and the rules for paying them. Dates are relative
/// to today so that the examples keep working.
/// </summary>
public sealed class ClaimStore(IJsonStore store, IConfiguration config, TimeProvider clock)
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly Dictionary<string, string> None = [];

    public ClaimLimits Limits { get; } = new(
        config.GetValue("Claims:AutoLimitPerClaim", 1000m), config.GetValue("Claims:AutoLimitPerDay", 5000m), config.GetValue("Claims:AutoMaxRecentClaims", 1));

    private static Policy MakePolicy(string number, string holder, string product, int from, int to, string[] covers, decimal maximum, decimal deductible)
    {
        var (start, end) = (Today.AddDays(from), Today.AddDays(to));
        var facts = $"{product} insurance for {holder}. Valid from {start:yyyy-MM-dd} to {end:yyyy-MM-dd}. Covers {string.Join(", ", covers)}. Maximum payout ${maximum}. Deductible ${deductible}.";
        return new Policy(number, holder, product, start, end, covers, maximum, deductible, [new Source(number, $"Policy {number}", "Terms", facts, "1")]);
    }

    private static readonly Dictionary<string, Policy> Policies = new[]
    {
        MakePolicy("P-100", "Ana Flores", "Home", -300, 65, ["WaterDamage", "Fire", "Theft"], 20000, 250),
        MakePolicy("P-200", "Ben Carter", "Travel", -200, 165, ["LostLuggage", "TripCancellation"], 3000, 50),
        MakePolicy("P-300", "Chen Wei", "Car", -425, -60, ["Collision", "Theft"], 15000, 500),
        MakePolicy("P-400", "Dana Novak", "Home", -250, 115, ["WaterDamage", "Fire", "Theft"], 10000, 100),
    }.ToDictionary(p => p.PolicyNumber);

    private static readonly Dictionary<string, PastClaim[]> Past = new()
    {
        ["P-100"] = [new("CLM-0712", "Fire", Today.AddDays(-700), 1900)],
        ["P-400"] = [new("CLM-0877", "Theft", Today.AddDays(-190), 1150), new("CLM-0931", "Theft", Today.AddDays(-75), 980)],
    };

    private static readonly Dictionary<string, StoredClaim> Samples = new StoredClaim[]
    {
        new("CLM-1001", "P-200", "LostLuggage", Today.AddDays(-9), Today.AddDays(-6), "The airline lost my suitcase. The total value is $480. I have attached the airline's report and receipts.",
            new Dictionary<string, string> { ["airline-report.txt"] = "Property report: one suitcase, not found after 5 days.", ["receipts.txt"] = "Suitcase $130, clothes $350. Total $480." }),
        new("CLM-1002", "P-100", "WaterDamage", Today.AddDays(-12), Today.AddDays(-10), "A pipe burst in the kitchen. The repair company's quote is $8200 in total.",
            new Dictionary<string, string> { ["quote.txt"] = "Kitchen floor and cabinets. Total $8200." }),
        new("CLM-1003", "P-300", "Collision", Today.AddDays(-20), Today.AddDays(-18), "I hit a post in a car park. The repair costs $760 in total.", None),
        new("CLM-1004", "P-400", "Theft", Today.AddDays(-8), Today.AddDays(-7), "My bicycle was stolen from the garage. The total value is $900.", None),
        new("CLM-1005", "P-200", "LostLuggage", Today.AddDays(-5), Today.AddDays(-4), "My bag did not arrive. Everything is listed on the attached receipt.",
            new Dictionary<string, string> { ["receipt.txt"] = "Bag $90, shoes $120, jacket $110. Total $320." }),
        new("CLM-1006", "P-100", "Theft", Today.AddDays(-15), Today.AddDays(-3), "Some things were taken from my garden shed. I am not sure yet what they were worth.", None),
    }.ToDictionary(c => c.ClaimId);

    private static string Key(string id) => $"claims/{id}";

    public Policy? FindPolicy(string number) => Policies.GetValueOrDefault(number);

    public async Task<(StoredClaim Claim, string? ETag)?> FindAsync(string id, CancellationToken ct)
    {
        if (id.Length > 40 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return null;
        if (await store.GetAsync<StoredClaim>(Key(id), ct) is { } saved) return (saved.Value, saved.ETag);
        return Samples.TryGetValue(id, out var sample) ? (sample, null) : null;
    }

    public async Task<List<StoredClaim>> ListAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, StoredClaim>(Samples);
        await foreach (var key in store.ListAsync("claims/", ct))
            if (await store.GetAsync<StoredClaim>(key, ct) is { Value: var claim }) all[claim.ClaimId] = claim;
        return [.. all.Values.OrderBy(c => c.ReportedDate).ThenBy(c => c.ClaimId, StringComparer.Ordinal)];
    }

    public async Task<PolicyHistory> HistoryAsync(string number, CancellationToken ct)
    {
        var paid = (await ListAsync(ct)).Where(c => c.PolicyNumber == number && c.Status == ClaimStatus.Approved)
            .Select(c => new PastClaim(c.ClaimId, c.Type, c.LossDate, c.Settlement!.Amount));
        var claims = Past.GetValueOrDefault(number, []).Concat(paid).OrderByDescending(c => c.LossDate).ToList();
        return new PolicyHistory(number, claims.Count(c => c.LossDate > Today.AddMonths(-12)), claims);
    }

    public async Task<StoredClaim> SubmitAsync(SubmitClaimRequest r, ActionContext action)
    {
        var claim = new StoredClaim($"CLM-{action.Id[..8].ToUpperInvariant()}", r.PolicyNumber, r.Type, r.LossDate, DateOnly.FromDateTime(action.At.UtcDateTime), r.Statement.Trim(), None);
        try { await store.PutAsync(Key(claim.ClaimId), claim, null, default); }
        catch (StoreConflictException) { } // an earlier attempt already stored it
        return claim;
    }

    /// <summary>Settles a claim once. Without a person's approval, it must be within every limit.</summary>
    public async Task<StoredClaim> SettleAsync(string id, SettleClaimRequest r, ActionContext action)
    {
        var (claim, etag) = await FindAsync(id, default) ?? throw new ActionRefusedException(404, $"There is no claim '{id}'.");
        if (claim.Settlement is { } earlier)
            return earlier.At == action.At ? claim : throw new ActionRefusedException(409, $"{id} was already settled: {earlier.Decision}, ${earlier.Amount}.");

        var policy = Policies[claim.PolicyNumber];
        if (r.Decision == ClaimDecision.Approved && r.Amount > policy.MaximumPayout) throw new ActionRefusedException(422, $"The policy pays at most ${policy.MaximumPayout}.");
        if (action.ApprovedBy is null && await WhyAPersonIsNeededAsync(claim, policy, r) is { } why) throw new ActionRefusedException(422, $"A person must decide: {why}");

        var settled = claim with { Settlement = new ClaimSettlement(r.Decision, r.Decision == ClaimDecision.Approved ? r.Amount : 0, r.Reason.Trim(), action.RequestedBy, action.ApprovedBy, action.At) };
        try { await store.PutAsync(Key(id), settled, etag, default); }
        catch (StoreConflictException) { throw new ActionRefusedException(409, $"{id} was just settled by someone else."); }
        return settled;
    }

    private async Task<string?> WhyAPersonIsNeededAsync(StoredClaim claim, Policy policy, SettleClaimRequest r)
    {
        if (r.Decision == ClaimDecision.Declined) return "only a person can decline a claim.";
        if (r.Amount > Limits.PerClaim) return $"${r.Amount} is above the automatic limit of ${Limits.PerClaim}.";
        if (claim.LossDate < policy.ValidFrom || claim.LossDate > policy.ValidTo) return "the policy wasn't valid on the date of the loss.";
        if (!policy.Covers.Contains(claim.Type)) return $"the policy doesn't cover {claim.Type}.";
        if ((await HistoryAsync(claim.PolicyNumber, default)).ClaimsInLast12Months is var recent && recent > Limits.MaxRecentClaims) return $"there are already {recent} claims on this policy in the last 12 months.";
        return await ReserveAsync(claim.ClaimId, r.Amount) ? null : $"the automatic limit of ${Limits.PerDay} per day is used up.";
    }

    /// <summary>Counts the payout towards today's limit. The etag keeps the total right when several claims are settled at once.</summary>
    private async Task<bool> ReserveAsync(string claimId, decimal amount)
    {
        var key = $"payouts/{clock.GetUtcNow():yyyy-MM-dd}";
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var today = await store.GetAsync<DailyPayouts>(key, default);
            var claims = today?.Value.Claims ?? [];
            claims[claimId] = amount;
            if (claims.Values.Sum() > Limits.PerDay) return false;
            try { await store.PutAsync(key, new DailyPayouts(claims), today?.ETag, default); return true; }
            catch (StoreConflictException) { await Task.Delay(Random.Shared.Next(5, 40)); }
        }
        return false;
    }

    public static void Map(RouteGroupBuilder read, RouteGroupBuilder act)
    {
        static IResult NotFound(string what) => ActionRunner.Problem(404, $"There is no {what}.");

        read.MapGet("/claims", async (ClaimStore claims, CancellationToken ct) => new ClaimList([.. (await claims.ListAsync(ct)).Select(c => c.ToSummary())], claims.Limits))
            .WithSummary("List claims and the limits for automatic payment");
        read.MapGet("/claims/{id}", async (string id, ClaimStore claims, CancellationToken ct) =>
                await claims.FindAsync(id, ct) is { } c ? Results.Ok(c.Claim.ToDetails()) : NotFound($"claim '{id}'"))
            .WithSummary("Read a claim").Produces<ClaimDetails>();
        read.MapGet("/claims/{id}/attachments/{name}", async (string id, string name, ClaimStore claims, CancellationToken ct) =>
                await claims.FindAsync(id, ct) is { } c && c.Claim.Attachments.TryGetValue(name, out var text)
                    ? Results.Ok(new ClaimAttachment(id, name, text, [new Source(id, $"Claim {id}", name, text, "1")])) : NotFound($"attachment '{name}' on claim '{id}'"))
            .WithSummary("Read a claim's attachment").Produces<ClaimAttachment>();
        read.MapGet("/policies/{number}", (string number, ClaimStore claims) => claims.FindPolicy(number) is { } p ? Results.Ok(p) : NotFound($"policy '{number}'"))
            .WithSummary("Read a policy").Produces<Policy>();
        read.MapGet("/policies/{number}/claims", async (string number, ClaimStore claims, CancellationToken ct) =>
                claims.FindPolicy(number) is null ? NotFound($"policy '{number}'") : Results.Ok(await claims.HistoryAsync(number, ct)))
            .WithSummary("List earlier claims on a policy").Produces<PolicyHistory>();

        act.MapPost("/claims", async (SubmitClaimRequest r, HttpContext http, ClaimStore claims, ActionRunner runner) =>
            {
                if (claims.FindPolicy(r.PolicyNumber ?? "") is null) return NotFound($"policy '{r.PolicyNumber}'");
                if (r.Type is not { Length: > 0 and <= 40 } || !r.Type.All(char.IsAsciiLetter)) return ActionRunner.Problem(400, "type must be a word of up to 40 letters, such as LostLuggage.");
                if (r.Statement?.Trim().Length is null or 0 or > 4000) return ActionRunner.Problem(400, "statement must be 1 to 4000 characters.");
                if (r.LossDate > Today.AddDays(1)) return ActionRunner.Problem(400, "lossDate can't be in the future.");
                return await runner.RunAsync(http, "claim.submit", "claims", r, async action =>
                {
                    var claim = await claims.SubmitAsync(r, action);
                    return (claim.ToDetails(), $"Submitted {claim.ClaimId}");
                });
            })
            .WithSummary("Submit a claim").Produces<ClaimDetails>();
        act.MapPost("/claims/{id}/settlement", async (string id, SettleClaimRequest r, HttpContext http, ClaimStore claims, ActionRunner runner) =>
            {
                if (!Enum.IsDefined(r.Decision)) return ActionRunner.Problem(400, "decision must be Approved or Declined.");
                if (r.Decision == ClaimDecision.Approved ? r.Amount <= 0 : r.Amount != 0) return ActionRunner.Problem(400, "amount must be above 0 to approve, and 0 to decline.");
                if (r.Reason?.Trim().Length is null or 0 or > 1000) return ActionRunner.Problem(400, "reason must be 1 to 1000 characters.");
                return await runner.RunAsync(http, "claim.settle", id, r, async action =>
                {
                    var claim = await claims.SettleAsync(id, r, action);
                    return (claim.ToDetails(), $"{r.Decision} ${r.Amount}{(action.ApprovedBy is null ? " automatically, within limits" : "")}: {r.Reason}");
                });
            })
            .WithSummary("Approve or decline a claim. Without X-Approved-By, the automatic limits apply").Produces<ClaimDetails>();
    }
}
