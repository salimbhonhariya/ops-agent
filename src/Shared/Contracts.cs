using System.Text.Json.Serialization;

namespace OpsAgent.Shared;

// The shapes shared by the Web API and the MCP tools.

[JsonConverter(typeof(JsonStringEnumConverter<DocumentStatus>))]
public enum DocumentStatus { Published, UnderReview, Archived }

[JsonConverter(typeof(JsonStringEnumConverter<TicketPriority>))]
public enum TicketPriority { Low, Normal, High }

/// <summary>
/// A passage an answer can cite. The agent numbers the "sources" array of any tool result,
/// so a new tool gets citations by returning one. Nothing in the agent needs to change.
/// </summary>
public sealed record Source(string DocumentId, string Title, string Section, string Text, string Version);

public sealed record SearchResponse(string Query, IReadOnlyList<Source> Sources);

public sealed record DocumentContent(string DocumentId, string Title, DocumentStatus Status, IReadOnlyList<Source> Sources);

public sealed record DocumentMetadata(
    string DocumentId, string Title, string Owner, string Category, string Version, string LastReviewed,
    DocumentStatus Status, IReadOnlyList<string> Tags, string? StatusReason, IReadOnlyList<Source> Sources);

public sealed record CreateTicketRequest(string Title, string Description, TicketPriority Priority, string? RelatedDocumentId);

public sealed record Ticket(
    string TicketId, string Title, string Description, TicketPriority Priority, string? RelatedDocumentId,
    string RequestedBy, string? ApprovedBy, DateTimeOffset CreatedAt);

public sealed record SetStatusRequest(DocumentStatus Status, string Reason);

public sealed record StatusChange(string DocumentId, DocumentStatus PreviousStatus, DocumentStatus Status, string Reason);

public sealed record AuditEntry(
    string Id, DateTimeOffset At, string Action, string Target, string RequestedBy, string? ApprovedBy, string? ApprovalId, string Summary);

/// <summary>Headers the MCP server sends to the Web API with every action. Values are URL-encoded.</summary>
public static class ActionHeaders
{
    public const string IdempotencyKey = "Idempotency-Key";
    public const string RequestedBy = "X-Requested-By";
    public const string ApprovedBy = "X-Approved-By";
    public const string ApprovalId = "X-Approval-Id";
}

/// <summary>MCP request metadata (_meta) the agent sends with an approved action.</summary>
public static class ActionMeta
{
    public const string IdempotencyKey = "opsagent/idempotencyKey";
    public const string RequestedBy = "opsagent/requestedBy";
    public const string ApprovedBy = "opsagent/approvedBy";
    public const string ApprovalId = "opsagent/approvalId";
}

public static class AppRoles
{
    public const string KnowledgeRead = "Knowledge.Read";
    public const string KnowledgeAct = "Knowledge.Act";
    public const string McpRead = "Mcp.Read";
    public const string McpAct = "Mcp.Act";
    public const string Supervisor = "Agent.Supervisor";
}
