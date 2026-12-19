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
    [GeneratedRegex("[a-z0-9]{3,}")] private static partial Regex Word();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var all = messages.ToList();
        var start = all.FindLastIndex(m => m.Role == ChatRole.User);
        var question = all[start].Text;
        var calls = all.Skip(start).SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        var results = all.Skip(start).SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => JsonDocument.Parse(r.Result?.ToString() ?? "{}").RootElement).ToList();
        var tools = options?.Tools?.Select(t => t.Name).ToHashSet() ?? [];
        bool Can(string tool) => tools.Contains(tool) && calls.All(c => c.Name != tool);

        var sources = results.Where(r => r.TryGetProperty("sources", out _)).SelectMany(r => r.GetProperty("sources").EnumerateArray()).ToList();
        var documentId = sources.Count > 0 ? sources[0].GetProperty("documentId").GetString() : null;

        (string Plan, string Tool, object Arguments)? next = null;
        if (Can("search_documents")) next = ("I'll search the knowledge base first.", "search_documents", new { query = question, top = 4 });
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
        foreach (var word in Regex.Split(text, @"(?<=\s)"))
        {
            await Task.Delay(8, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, word);
        }
        if (next is { } call)
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent($"call_{Guid.NewGuid():N}", call.Tool,
                JsonSerializer.SerializeToElement(call.Arguments).EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToDictionary(p => p.Name, p => (object?)p.Value))]);
    }

    private static string Answer(string question, List<JsonElement> sources, List<JsonElement> results)
    {
        var parts = new List<string>();
        foreach (var r in results)
        {
            if (r.TryGetProperty("ticketId", out var ticket)) parts.Add($"Ticket {ticket.GetString()} was created.");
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
