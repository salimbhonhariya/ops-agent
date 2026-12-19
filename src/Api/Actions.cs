using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpsAgent.Shared;

namespace OpsAgent.Api;

/// <summary>Who asked for an action, who approved it, and the ID derived from its idempotency key.</summary>
public sealed record ActionContext(string Id, DateTimeOffset At, string RequestedBy, string? ApprovedBy, string? ApprovalId);

/// <summary>The action is not allowed. Nothing was changed, and the same key may be used again.</summary>
public sealed class ActionRefusedException(int status, string detail) : Exception(detail) { public int Status => status; }

public sealed record IdempotencyRecord(string RequestHash, DateTimeOffset FirstSeen, DateTimeOffset LeaseStart, JsonElement? Response);

/// <summary>
/// Runs an action at most once per Idempotency-Key and writes an audit entry for it.
/// Repeating a finished request returns the first result instead of acting again.
/// </summary>
public sealed class ActionRunner(IJsonStore store, TimeProvider clock, ILogger<ActionRunner> logger)
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    public async Task<IResult> RunAsync<TRequest, TResponse>(
        HttpContext http, string action, string target, TRequest request,
        Func<ActionContext, Task<(TResponse Response, string Summary)>> execute)
    {
        var ct = http.RequestAborted;
        var key = http.Request.Headers[ActionHeaders.IdempotencyKey].ToString();
        if (key.Length is < 8 or > 200) return Problem(400, "Send an Idempotency-Key header of 8 to 200 characters.");
        if (Header(http, ActionHeaders.RequestedBy) is not { } requestedBy) return Problem(400, $"The {ActionHeaders.RequestedBy} header is required.");

        var id = Hash($"{action}|{target}|{key}")[..32];
        var requestHash = Hash(JsonSerializer.Serialize(request, Platform.Json));
        var recordKey = $"idempotency/{id}";
        var now = clock.GetUtcNow();
        var record = new IdempotencyRecord(requestHash, now, now, null);
        string etag;
        try { etag = await store.PutAsync(recordKey, record, null, ct); }
        catch (StoreConflictException)
        {
            if (await store.GetAsync<IdempotencyRecord>(recordKey, ct) is not { } existing) return Busy();
            if (existing.Value.RequestHash != requestHash) return Problem(422, "This Idempotency-Key was already used for a different request.");
            if (existing.Value.Response is { } previous)
            {
                http.Response.Headers["Idempotency-Replayed"] = "true";
                return Results.Json(previous, Platform.Json);
            }
            if (now - existing.Value.LeaseStart < Lease) return Busy();
            // The earlier attempt stopped halfway. Actions use IDs derived from the key, so repeating one is safe.
            record = existing.Value with { LeaseStart = now };
            try { etag = await store.PutAsync(recordKey, record, existing.ETag, ct); }
            catch (StoreConflictException) { return Busy(); }
        }

        var context = new ActionContext(id, record.FirstSeen, requestedBy, Header(http, ActionHeaders.ApprovedBy), Header(http, ActionHeaders.ApprovalId));
        try
        {
            // From here on, finish even if the caller disconnects, so the action and its audit entry stay together.
            var (response, summary) = await execute(context);
            await WriteAuditAsync(new AuditEntry(id, context.At, action, target, requestedBy, context.ApprovedBy, context.ApprovalId, summary));
            await store.PutAsync(recordKey, record with { Response = JsonSerializer.SerializeToElement(response, Platform.Json) }, etag, default);
            return Results.Json(response, Platform.Json);
        }
        catch (ActionRefusedException ex)
        {
            await store.DeleteAsync(recordKey, default);
            logger.LogInformation("Refused {Action} on {Target}: {Reason}", action, target, ex.Message);
            return Problem(ex.Status, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Action {Action} on {Target} failed ({Id})", action, target, id);
            // End the lease so a retry can continue at once. If this also fails, the lease runs out by itself.
            try { await store.PutAsync(recordKey, record with { LeaseStart = default }, etag, default); }
            catch (Exception inner) { logger.LogWarning(inner, "Could not release {Id}", id); }
            throw;
        }
    }

    private async Task WriteAuditAsync(AuditEntry entry)
    {
        // Descending ticks put the newest entry first in an alphabetical listing.
        var key = $"audit/{DateTime.MaxValue.Ticks - entry.At.UtcTicks:D19}-{entry.Id}";
        try { await store.PutAsync(key, entry, null, default); }
        catch (StoreConflictException) { return; } // already written by an earlier attempt
        logger.LogInformation("AUDIT {Action} {Target} requestedBy={RequestedBy} approvedBy={ApprovedBy} approvalId={ApprovalId} id={Id}",
            entry.Action, entry.Target, entry.RequestedBy, entry.ApprovedBy, entry.ApprovalId, entry.Id);
    }

    public static IResult Problem(int status, string detail) => Results.Problem(detail, statusCode: status);

    private static IResult Busy() => Problem(409, "This request is already running. Try again shortly.");

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string? Header(HttpContext http, string name)
    {
        var value = Uri.UnescapeDataString(http.Request.Headers[name].ToString()).Trim();
        return value.Length is > 0 and <= 200 && !value.Any(char.IsControl) ? value : null;
    }
}
