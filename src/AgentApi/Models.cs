using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace OpsAgent.AgentApi;

public static class Models
{
    private const string TokenScope = "https://ai.azure.com/.default";

    /// <summary>
    /// Azure OpenAI in Microsoft Foundry, with Entra ID tokens and no API key. Uses the
    /// Responses API: the newest models don't support tools with reasoning on Chat Completions.
    /// </summary>
    public static IChatClient CreateAzure(AiOptions ai, TokenCredential credential, PipelineTransport? transport = null)
    {
        var options = new ResponsesClientOptions { Endpoint = new Uri(new Uri(ai.Endpoint!), "openai/v1/") };
        if (transport is not null) options.Transport = transport;
        return new ResponsesClient(new BearerTokenPolicy(credential, TokenScope), options).AsIChatClient(ai.Deployment);
    }

    public static ChatOptions CreateOptions(AiOptions ai, IEnumerable<AITool> tools) => new()
    {
        Tools = [.. tools],
        MaxOutputTokens = ai.MaxOutputTokens,
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low },
        // Don't keep conversations in the AI service. The agent stores its own state.
        RawRepresentationFactory = _ => new CreateResponseOptions { StoredOutputEnabled = false },
    };
}

/// <summary>
/// Stands in for the model on a developer machine and in tests: no Azure, no cost, same
/// result every time. It follows simple rules and answers only with sentences copied from
/// the sources. It uses whatever tools the MCP server offers, like the real model.
/// </summary>
public sealed partial class DemoChatClient : IChatClient
{
    [GeneratedRegex(@"\b(create|open|raise|file|log)\b.*\bticket\b", RegexOptions.IgnoreCase)] private static partial Regex WantsTicket();
    [GeneratedRegex(@"\b(archive|flag|publish)\b", RegexOptions.IgnoreCase)] private static partial Regex WantsStatus();
    [GeneratedRegex(@"\b(owner|owns|version|reviewed|status|metadata|category)\b", RegexOptions.IgnoreCase)] private static partial Regex WantsMetadata();
    [GeneratedRegex(@"\bCLM-[0-9A-Z]+\b", RegexOptions.IgnoreCase)] private static partial Regex ClaimId();
    [GeneratedRegex(@"\b(process|settle|pay)\b", RegexOptions.IgnoreCase)] private static partial Regex WantsSettlement();
    [GeneratedRegex(@"(?:\btotal\b[^$]*\$|\$(?=\d+ in total))(\d+)", RegexOptions.IgnoreCase)] private static partial Regex Amount();
    [GeneratedRegex("[a-z0-9]{3,}")] private static partial Regex Word();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var all = messages.ToList();
        if (DemoConductor.Next(all) is { } turn)
        {
            await Task.Delay(250, cancellationToken); // slow enough to follow on screen
            if (turn.Text.Length > 0) yield return new ChatResponseUpdate(ChatRole.Assistant, turn.Text);
            foreach (var (tool, arguments) in turn.Calls) yield return new ChatResponseUpdate(ChatRole.Assistant, [Call(tool, arguments)]);
            yield break;
        }
        var start = all.FindLastIndex(m => m.Role == ChatRole.User);
        var question = all[start].Text;
        if (question.Split(AgentService.SourcesMarker, 2) is [var asked, var found])
        {
            foreach (var word in Words(Draft(asked, JsonDocument.Parse(found).RootElement)))
            {
                await Task.Delay(8, cancellationToken);
                yield return new ChatResponseUpdate(ChatRole.Assistant, word);
            }
            yield break;
        }
        var calls = all.Skip(start).SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        var results = all.Skip(start).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => JsonDocument.Parse(r.Result?.ToString() ?? "{}").RootElement).ToList();
        var tools = options?.Tools?.Select(t => t.Name).ToHashSet() ?? [];
        bool Can(string tool) => tools.Contains(tool) && calls.All(c => c.Name != tool);

        var sources = results.Where(r => r.TryGetProperty("sources", out _)).SelectMany(r => r.GetProperty("sources").EnumerateArray()).ToList();
        var documentId = sources.Count > 0 ? sources[0].GetProperty("documentId").GetString() : null;

        (string Plan, string Tool, object Arguments)? next = null;
        if (ClaimId().Match(question) is { Success: true } id)
        {
            var claim = results.FirstOrDefault(r => r.TryGetProperty("statement", out _));
            var policy = results.FirstOrDefault(r => r.TryGetProperty("deductible", out _));
            if (Can("get_claim")) next = ("I'll read the claim first.", "get_claim", new { claimId = id.Value.ToUpperInvariant() });
            else if (claim.ValueKind != JsonValueKind.Undefined && Can("get_policy")) next = ("Next I'll check the policy.", "get_policy", new { policyNumber = claim.GetProperty("policyNumber").GetString() });
            else if (policy.ValueKind != JsonValueKind.Undefined && WantsSettlement().IsMatch(question) && Can("settle_claim") && Amount().Match(claim.GetProperty("statement").GetString()!) is { Success: true } value)
            {
                var payout = decimal.Parse(value.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - policy.GetProperty("deductible").GetDecimal();
                next = ("Paying a claim needs a supervisor's approval.", "settle_claim", new { claimId = id.Value.ToUpperInvariant(), decision = "Approved", amount = payout, reason = "Claimed value minus the deductible." });
            }
        }
        else if (Can("search_documents")) next = ("I'll search the knowledge base first.", "search_documents", new { query = question, top = 4 });
        else if (documentId is not null && WantsMetadata().IsMatch(question) && Can("get_document_metadata"))
            next = ("Next I'll check the document's details.", "get_document_metadata", new { documentId });
        else if (documentId is not null && WantsStatus().Match(question) is { Success: true } verb && Can("set_document_status"))
        {
            var status = verb.Value.ToLowerInvariant() switch { "archive" => "Archived", "publish" => "Published", _ => "UnderReview" };
            next = ("Changing a document needs a supervisor's approval.", "set_document_status", new { documentId, status, reason = $"Requested: {question}" });
        }
        else if (WantsTicket().IsMatch(question) && Can("create_ticket"))
            next = ("Creating a ticket needs a supervisor's approval.", "create_ticket", new { title = question[..Math.Min(question.Length, 110)], description = $"Requested through the agent: {question}", relatedDocumentId = documentId });

        var text = next?.Plan ?? Answer(question, sources, results);
        foreach (var word in Words(text))
        {
            await Task.Delay(8, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, word);
        }
        if (next is { } call)
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Call(call.Tool, call.Arguments)]);
    }

    private static FunctionCallContent Call(string tool, object arguments) => new($"call_{Guid.NewGuid():N}", tool,
        JsonSerializer.SerializeToElement(arguments).EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToDictionary(p => p.Name, p => (object?)p.Value));

    private static string[] Words(string text) => Regex.Split(text, @"(?<=\s)");

    private static string Draft(string question, JsonElement result)
    {
        List<JsonElement> sources = result.TryGetProperty("sources", out var s) ? [.. s.EnumerateArray()] : [];
        var answer = Answer(question, sources, []);
        if (sources.Count > 0 && !answer.Contains('[')) answer = $"{sources[0].GetProperty("text").GetString()} [{sources[0].GetProperty("citation").GetInt32()}]";
        if (WantsTicket().IsMatch(question)) answer += $"\n\nHere is a draft for a ticket you can open yourself:\nTitle: {question[..Math.Min(question.Length, 110)]}\nDescription: What happened, since when, and what you need.";
        else if (ClaimId().IsMatch(question) && WantsSettlement().IsMatch(question)) answer += "\n\nHere is a draft for your decision:\nCheck that the policy was valid and covers this loss, subtract the deductible from the proven value, and record your decision with the reason.";
        else if (WantsStatus().IsMatch(question)) answer += "\n\nI can't change documents. You can ask the document's owner to do this.";
        return answer;
    }

    private static string Answer(string question, List<JsonElement> sources, List<JsonElement> results)
    {
        var parts = new List<string>();
        foreach (var r in results)
        {
            if (r.TryGetProperty("ticketId", out var ticket)) parts.Add($"Ticket {ticket.GetString()} was created.");
            else if (r.TryGetProperty("settlement", out var s) && s.ValueKind == JsonValueKind.Object) parts.Add($"Claim {r.GetProperty("claimId").GetString()} was {s.GetProperty("decision").GetString()!.ToLowerInvariant()}: ${s.GetProperty("amount")}.");
            else if (r.TryGetProperty("previousStatus", out _)) parts.Add($"The status of {r.GetProperty("documentId").GetString()} is now {r.GetProperty("status").GetString()}.");
            else if (r.TryGetProperty("error", out var error)) parts.Add($"One step wasn't done: {error.GetString()}");
        }
        var words = Word().Matches(question.ToLowerInvariant()).Select(m => m.Value).ToHashSet();
        var best = sources.SelectMany(s => Regex.Split(s.GetProperty("text").GetString()!, @"(?<=[.!?])\s+")
                .Select(t => (Text: t, Number: s.GetProperty("citation").GetInt32(), Hits: Word().Matches($"{t} {s.GetProperty("section").GetString()}".ToLowerInvariant()).Select(m => m.Value).Distinct().Count(words.Contains))))
            .Where(s => s.Hits > 0).OrderByDescending(s => s.Hits).DistinctBy(s => s.Text).Take(2);
        parts.AddRange(best.Select(s => $"{s.Text} [{s.Number}]"));
        return parts.Count > 0 ? string.Join(' ', parts) : "I couldn't find that in the knowledge base.";
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
