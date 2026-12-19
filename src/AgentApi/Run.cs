using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace OpsAgent.AgentApi;

public enum RunStatus { Running, AwaitingApproval, Completed, Failed }
public enum StepStatus { Running, Done, Failed, AwaitingApproval, Rejected }

public sealed record Citation(int Number, string DocumentId, string Title, string Section, string Text, string Version);

/// <summary>One line in the trace: a tool call and what came of it.</summary>
public sealed class ToolStep
{
    public required string CallId { get; init; }
    public required string Tool { get; init; }
    public required string Title { get; init; }
    public required JsonElement Arguments { get; init; }
    public bool NeedsApproval { get; init; }
    public StepStatus Status { get; set; }
    public string? Result { get; set; }
    public string? DecidedBy { get; set; }
    public string? Reason { get; set; }

    /// <summary>Null until a supervisor decides.</summary>
    public bool? Approved { get; set; }
}

/// <summary>Everything needed to pause a run and continue it later, on any replica.</summary>
public sealed class AgentRun
{
    public required string Id { get; init; }
    public required string OwnerId { get; init; }
    public required string OwnerName { get; init; }
    public required string Question { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public RunStatus Status { get; set; }
    public List<ChatMessage> Messages { get; set; } = [];
    public List<ToolStep> Steps { get; set; } = [];
    public List<string> Plans { get; set; } = [];
    public List<Citation> Citations { get; set; } = [];
    public int ModelCalls { get; set; }
    public string? Answer { get; set; }
    public bool Grounded { get; set; }
    public string? Error { get; set; }

    [JsonIgnore]
    public IEnumerable<ToolStep> Waiting => Steps.Where(s => s.Status == StepStatus.AwaitingApproval);

    public static string Key(string id) => $"runs/{id}";
    public static string ApprovalKey(string id) => $"approvals/{id}";

    public static JsonSerializerOptions Json { get; } = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        // The AI library's options know how to save chat messages with tool calls in them.
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions);
        options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

/// <summary>What the browser sees. The message history and prompts stay on the server.</summary>
public sealed record RunView(
    string Id, string Question, string RequestedBy, DateTimeOffset CreatedAt, RunStatus Status, IReadOnlyList<ToolStep> Steps,
    IReadOnlyList<string> Plans, IReadOnlyList<Citation> Citations, string? Answer, bool Grounded, string? Error)
{
    public static RunView From(AgentRun r) =>
        new(r.Id, r.Question, r.OwnerName, r.CreatedAt, r.Status, r.Steps, r.Plans, r.Citations, r.Answer, r.Grounded, r.Error);
}
