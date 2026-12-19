using System.ComponentModel;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpsAgent.Shared;

namespace OpsAgent.McpServer;

/// <summary>Safe to call at any time: these tools only look things up.</summary>
[McpServerToolType, Authorize(Policy = "read")]
public sealed class ReadTools(KnowledgeApi api)
{
    [McpServerTool(Name = "search_documents", Title = "Search documents", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Searches the company knowledge base and returns matching passages. Use this first for any question about policies, processes or IT help.")]
    public Task<SearchResponse> Search(
        [Description("Keywords or a short question")] string query,
        [Description("How many passages to return, 1 to 10")] int top = 5,
        CancellationToken ct = default) =>
        api.GetAsync<SearchResponse>($"api/documents/search?q={Uri.EscapeDataString(query)}&top={top}", ct);

    [McpServerTool(Name = "get_document", Title = "Read a document", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns every section of one document. Use it when search passages don't give enough detail.")]
    public Task<DocumentContent> Get([Description("Document ID from a search result, such as vpn-access")] string documentId, CancellationToken ct) =>
        api.GetAsync<DocumentContent>($"api/documents/{Uri.EscapeDataString(documentId)}", ct);

    [McpServerTool(Name = "get_document_metadata", Title = "Inspect a document", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns a document's owner, category, version, last review date and status.")]
    public Task<DocumentMetadata> Metadata([Description("Document ID from a search result, such as vpn-access")] string documentId, CancellationToken ct) =>
        api.GetAsync<DocumentMetadata>($"api/documents/{Uri.EscapeDataString(documentId)}/metadata", ct);

    [McpServerTool(Name = "get_ticket", Title = "Look up a ticket", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns one support ticket.")]
    public Task<Ticket> GetTicket([Description("Ticket ID, such as TKT-1A2B3C4D5E")] string ticketId, CancellationToken ct) =>
        api.GetAsync<Ticket>($"api/tickets/{Uri.EscapeDataString(ticketId)}", ct);
}

/// <summary>These tools change something, so a person has to approve each call.</summary>
[McpServerToolType, Authorize(Policy = "act")]
public sealed class ActionTools(KnowledgeApi api, ActorResolver actors)
{
    [McpServerTool(Name = "create_ticket", Title = "Create a ticket", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Creates a support ticket. A person must approve it first.")]
    public Task<Ticket> CreateTicket(
        RequestContext<CallToolRequestParams> context,
        [Description("Short summary, up to 120 characters")] string title,
        [Description("What is needed and why")] string description,
        [Description("Low, Normal or High")] TicketPriority priority = TicketPriority.Normal,
        [Description("ID of a related document, if there is one")] string? relatedDocumentId = null,
        CancellationToken ct = default) =>
        api.ActAsync<Ticket>(HttpMethod.Post, "api/tickets", new CreateTicketRequest(title, description, priority, relatedDocumentId), actors.Resolve(context), ct);

    [McpServerTool(Name = "set_document_status", Title = "Change a document's status", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Publishes a document, flags it for review, or archives it. Archived documents disappear from search. A person must approve it first.")]
    public Task<StatusChange> SetStatus(
        RequestContext<CallToolRequestParams> context,
        [Description("Document ID, such as legacy-backup")] string documentId,
        [Description("Published, UnderReview or Archived")] DocumentStatus status,
        [Description("Why the status is changing")] string reason,
        CancellationToken ct = default) =>
        api.ActAsync<StatusChange>(HttpMethod.Put, $"api/documents/{Uri.EscapeDataString(documentId)}/status", new SetStatusRequest(status, reason), actors.Resolve(context), ct);
}

/// <summary>
/// Works out who is responsible for an action:
/// - a person signed in to the remote server is named by their own token;
/// - an app (the agent) must say who asked and who approved, or the call is refused. Settling a
///   claim may arrive without an approval, because the Web API then enforces its own limits;
/// - over stdio it's the local user, whose MCP client asks before running the tool.
/// </summary>
public sealed class ActorResolver(bool isStdio)
{
    public Actor Resolve(RequestContext<CallToolRequestParams> context, bool approvalOptional = false)
    {
        string? Meta(string key) => context.Params?.Meta?[key]?.ToString() is { Length: > 0 and <= 200 } value ? value : null;
        var key = Meta(ActionMeta.IdempotencyKey) ?? Guid.NewGuid().ToString("N");

        if (context.User is { } user && user.FindFirst("scp") is not null)
            return new Actor(Name(user), Name(user), null, key);

        var (requestedBy, approvedBy, approvalId) = (Meta(ActionMeta.RequestedBy), Meta(ActionMeta.ApprovedBy), Meta(ActionMeta.ApprovalId));
        if (requestedBy is not null && approvedBy is not null && approvalId is not null) return new Actor(requestedBy, approvedBy, approvalId, key);
        if (approvalOptional && requestedBy is not null && approvedBy is null) return new Actor(requestedBy, null, null, key);
        if (isStdio) return new Actor($"{Environment.UserName} (local MCP client)", null, null, key);
        throw new McpException("This action needs a person's approval. The caller didn't say who asked for it and who approved it.");
    }

    private static string Name(ClaimsPrincipal user) => user.FindFirstValue("preferred_username") ?? user.FindFirstValue("name") ?? user.FindFirstValue("oid") ?? "unknown";
}
