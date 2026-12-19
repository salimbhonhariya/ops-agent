using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol;
using OpsAgent.Shared;

namespace OpsAgent.McpServer;

/// <summary>Who is behind an action, and which approval allowed it.</summary>
public sealed record Actor(string RequestedBy, string? ApprovedBy, string? ApprovalId, string IdempotencyKey);

/// <summary>Typed client for the Web API. Errors become messages the model can act on.</summary>
public sealed class KnowledgeApi(HttpClient http, ILogger<KnowledgeApi> logger)
{
    public Task<T> GetAsync<T>(string path, CancellationToken ct) => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), ct);

    public Task<T> ActAsync<T>(HttpMethod method, string path, object body, Actor actor, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Platform.Json) };
        // Automatic retries resend the same key, so the API never performs an action twice.
        request.Headers.Add(ActionHeaders.IdempotencyKey, actor.IdempotencyKey);
        request.Headers.Add(ActionHeaders.RequestedBy, Uri.EscapeDataString(actor.RequestedBy));
        if (actor.ApprovedBy is not null) request.Headers.Add(ActionHeaders.ApprovedBy, Uri.EscapeDataString(actor.ApprovedBy));
        if (actor.ApprovalId is not null) request.Headers.Add(ActionHeaders.ApprovalId, Uri.EscapeDataString(actor.ApprovalId));
        return SendAsync<T>(request, ct);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The Web API could not be reached at {Address}", http.BaseAddress);
            throw new McpException("The Knowledge API could not be reached. Check that it's running and that Api__BaseUrl is correct.");
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return (await response.Content.ReadFromJsonAsync<T>(Platform.Json, ct))!;
            logger.LogWarning("The Web API answered {Status} to {Method} {Path}", (int)response.StatusCode, request.Method, request.RequestUri?.AbsolutePath);
            throw new McpException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The MCP server isn't allowed to do this on the Knowledge API.",
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity => await DetailAsync(response, ct),
                _ => "The Knowledge API had a problem. Try again later.",
            });
        }
    }

    private static async Task<string> DetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return problem.GetProperty("detail").GetString() ?? "The request was rejected.";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return "The request was rejected."; }
    }
}
