using OpsAgent.Api;
using OpsAgent.Shared;

var builder = WebApplication.CreateBuilder(args);
var auth = builder.ReadAuth();
builder.AddPlatform();
builder.AddJsonStore(Platform.Json);
builder.AddTokenAuth(auth, AppRoles.KnowledgeRead, AppRoles.KnowledgeAct);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("read", p => p.RequireRole(AppRoles.KnowledgeRead))
    .AddPolicy("act", p => p.RequireRole(AppRoles.KnowledgeAct));
builder.Services.AddSingleton(TimeProvider.System).AddSingleton<Library>().AddSingleton<ActionRunner>().AddSingleton<ClaimStore>();
builder.Services.ConfigureHttpJsonOptions(o => Platform.Configure(o.SerializerOptions));
builder.Services.AddProblemDetails();
// Answer a malformed request with 400 in every environment. In Development, .NET 10 would throw instead.
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
builder.Services.AddOpenApi();

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.MapHealth(http => http.RequestServices.GetRequiredService<IJsonStore>().CheckAsync(http.RequestAborted));

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "Knowledge API"));
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
}

var read = app.MapGroup("/api").RequireAuthorization("read").WithTags("Read-only");
var act = app.MapGroup("/api").RequireAuthorization("act").WithTags("Supervised actions");

read.MapGet("/documents/search", async (string q, int? top, Library library, CancellationToken ct) =>
        q.Trim().Length is 0 or > 500 ? ActionRunner.Problem(400, "q must be 1 to 500 characters.")
        : Results.Ok(await library.SearchAsync(q, Math.Clamp(top ?? 5, 1, 10), ct)))
    .WithSummary("Search the knowledge base").Produces<SearchResponse>();

read.MapGet("/documents/{id}", async (string id, Library library, CancellationToken ct) =>
        library.Find(id) is not { } doc ? NotFound($"document '{id}'")
        : Results.Ok(new DocumentContent(doc.Id, doc.Title, (await library.GetStateAsync(id, ct)).Status, [.. doc.Sections.Select(doc.ToSource)])))
    .WithSummary("Read a whole document").Produces<DocumentContent>();

read.MapGet("/documents/{id}/metadata", async (string id, Library library, CancellationToken ct) =>
    {
        if (library.Find(id) is not { } doc) return NotFound($"document '{id}'");
        var state = await library.GetStateAsync(id, ct);
        var facts = $"Owner: {doc.Owner}. Category: {doc.Category}. Version: {doc.Version}. Last reviewed: {doc.LastReviewed}. Status: {state.Status}.";
        return Results.Ok(new DocumentMetadata(doc.Id, doc.Title, doc.Owner, doc.Category, doc.Version, doc.LastReviewed, state.Status,
            doc.Tags, state.Reason is "" ? null : state.Reason, [new Source(doc.Id, doc.Title, "Metadata", facts, doc.Version)]));
    })
    .WithSummary("Inspect a document's owner, version and status").Produces<DocumentMetadata>();

read.MapGet("/tickets/{id}", async (string id, IJsonStore store, CancellationToken ct) =>
        id.Length <= 40 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && await store.GetAsync<Ticket>($"tickets/{id}", ct) is { } ticket
            ? Results.Ok(ticket.Value) : NotFound($"ticket '{id}'"))
    .WithSummary("Look up a ticket").Produces<Ticket>();

act.MapPost("/tickets", async (CreateTicketRequest request, HttpContext http, Library library, IJsonStore store, ActionRunner runner) =>
    {
        if (request.Title?.Trim().Length is null or 0 or > 120) return ActionRunner.Problem(400, "title must be 1 to 120 characters.");
        if (request.Description?.Trim().Length is null or 0 or > 4000) return ActionRunner.Problem(400, "description must be 1 to 4000 characters.");
        if (!Enum.IsDefined(request.Priority)) return ActionRunner.Problem(400, "priority must be Low, Normal or High.");
        if (request.RelatedDocumentId is { Length: > 0 } related && library.Find(related) is null) return NotFound($"document '{related}'");
        return await runner.RunAsync(http, "ticket.create", "tickets", request, async action =>
        {
            // The ID comes from the idempotency key, so a retry can't create a second ticket.
            var ticket = new Ticket($"TKT-{action.Id[..10].ToUpperInvariant()}", request.Title.Trim(), request.Description.Trim(), request.Priority,
                request.RelatedDocumentId, action.RequestedBy, action.ApprovedBy, action.At);
            var key = $"tickets/{ticket.TicketId}";
            try { await store.PutAsync(key, ticket, null, default); }
            catch (StoreConflictException)
            {
                // Expected when an earlier attempt got this far. Anything else is a real ID clash.
                if ((await store.GetAsync<Ticket>(key, default))?.Value.CreatedAt != ticket.CreatedAt) throw;
            }
            return (ticket, $"Created {ticket.TicketId}: {ticket.Title}");
        });
    })
    .WithSummary("Create a ticket").Produces<Ticket>();

act.MapPut("/documents/{id}/status", async (string id, SetStatusRequest request, HttpContext http, Library library, IJsonStore store, ActionRunner runner) =>
    {
        if (library.Find(id) is null) return NotFound($"document '{id}'");
        if (!Enum.IsDefined(request.Status)) return ActionRunner.Problem(400, "status must be Published, UnderReview or Archived.");
        if (request.Reason?.Trim().Length is null or 0 or > 500) return ActionRunner.Problem(400, "reason must be 1 to 500 characters.");
        return await runner.RunAsync(http, "document.status", id, request, async _ =>
        {
            var current = await store.GetAsync<DocumentState>(Library.StateKey(id), default);
            await store.PutAsync(Library.StateKey(id), new DocumentState(request.Status, request.Reason.Trim()), current?.ETag, default);
            var change = new StatusChange(id, current?.Value.Status ?? DocumentStatus.Published, request.Status, request.Reason.Trim());
            return (change, $"{change.PreviousStatus} -> {change.Status}: {change.Reason}");
        });
    })
    .WithSummary("Publish, flag for review or archive a document").Produces<StatusChange>();

act.MapGet("/audit", async (int? top, IJsonStore store, CancellationToken ct) =>
    {
        var entries = new List<AuditEntry>();
        await foreach (var key in store.ListAsync("audit/", ct))
        {
            if (await store.GetAsync<AuditEntry>(key, ct) is { } entry) entries.Add(entry.Value);
            if (entries.Count == Math.Clamp(top ?? 20, 1, 100)) break;
        }
        return entries;
    })
    .WithSummary("List recent actions, newest first");

ClaimStore.Map(read, act);

app.Run();

static IResult NotFound(string what) => ActionRunner.Problem(404, $"There is no {what}.");

namespace OpsAgent.Api { public sealed class ApiMarker; }
