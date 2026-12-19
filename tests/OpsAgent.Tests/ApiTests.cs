using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpsAgent.Shared;

namespace OpsAgent.Tests;

public sealed class ApiTests : IDisposable
{
    private readonly ApiFactory _api = new();
    public void Dispose() => _api.Dispose();

    private static HttpRequestMessage Act(HttpMethod method, string path, object body, string? key = "key-12345678")
    {
        var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: Platform.Json) };
        if (key is not null) request.Headers.Add(ActionHeaders.IdempotencyKey, key);
        request.Headers.Add(ActionHeaders.RequestedBy, "Zo%C3%AB");
        request.Headers.Add(ActionHeaders.ApprovedBy, "sam");
        return request;
    }

    private static CreateTicketRequest Ticket(string title = "New laptop") => new(title, "Mine is broken", TicketPriority.Normal, "laptop-replacement");

    [Theory]
    [InlineData("How long must a password be?", "password-policy", "Password rules")]
    [InlineData("vpn disconnects", "vpn-access", "Connection problems")]
    [InlineData("I lost my laptop", "laptop-replacement", "Lost or stolen laptops")]
    public async Task Search_puts_the_right_passage_first(string query, string document, string section)
    {
        var result = await _api.CreateClient().GetFromJsonAsync<SearchResponse>($"/api/documents/search?q={Uri.EscapeDataString(query)}", Platform.Json);
        Assert.Equal((document, section), (result!.Sources[0].DocumentId, result.Sources[0].Section));
    }

    [Fact]
    public async Task Unknown_or_invalid_input_is_refused()
    {
        var http = _api.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/documents/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/tickets/..%2Faudit")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/documents/search?q=%20")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket(""), "key-00000001"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket(), null))).StatusCode);
    }

    [Fact]
    public async Task Repeating_a_request_returns_the_first_result_and_acts_once()
    {
        var http = _api.CreateClient();
        var first = await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket()));
        var again = await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket()));
        Assert.Equal(await first.Content.ReadFromJsonAsync<Ticket>(Platform.Json), await again.Content.ReadFromJsonAsync<Ticket>(Platform.Json));
        Assert.True(again.Headers.Contains("Idempotency-Replayed"));
        var entry = Assert.Single(await _api.AuditAsync());
        Assert.Equal(("ticket.create", "Zoë", "sam"), (entry.Action, entry.RequestedBy, entry.ApprovedBy));

        var different = await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket("Something else")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, different.StatusCode);
    }

    [Fact]
    public async Task Simultaneous_duplicates_act_once()
    {
        var http = _api.CreateClient();
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket()))));
        Assert.All(all, r => Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, r.StatusCode.ToString()));
        Assert.Contains(all, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(await _api.AuditAsync());
    }

    [Fact]
    public async Task Archived_documents_leave_search_and_the_audit_lists_newest_first()
    {
        var http = _api.CreateClient();
        await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket(), "key-00000001"));
        var change = await http.SendAsync(Act(HttpMethod.Put, "/api/documents/legacy-backup/status", new SetStatusRequest(DocumentStatus.Archived, "Out of date")));
        change.EnsureSuccessStatusCode();

        var search = await http.GetFromJsonAsync<SearchResponse>("/api/documents/search?q=tape%20backup", Platform.Json);
        Assert.DoesNotContain(search!.Sources, s => s.DocumentId == "legacy-backup");
        var metadata = await http.GetFromJsonAsync<DocumentMetadata>("/api/documents/legacy-backup/metadata", Platform.Json);
        Assert.Equal((DocumentStatus.Archived, "Out of date"), (metadata!.Status, metadata.StatusReason));
        Assert.Equal(["document.status", "ticket.create"], (await _api.AuditAsync()).Select(a => a.Action));
    }

    [Fact]
    public async Task Reading_and_acting_need_different_roles()
    {
        var http = _api.CreateClient();
        http.DefaultRequestHeaders.Add("X-Dev-Roles", AppRoles.KnowledgeRead);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/documents/vpn-access")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Act(HttpMethod.Post, "/api/tickets", Ticket()))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/audit")).StatusCode);
    }

    [Fact]
    public async Task OpenApi_describes_every_endpoint()
    {
        var document = await _api.CreateClient().GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var paths = document.GetProperty("paths").EnumerateObject().Select(p => p.Name).Order();
        Assert.Equal(["/api/audit", "/api/documents/search", "/api/documents/{id}", "/api/documents/{id}/metadata", "/api/documents/{id}/status", "/api/tickets", "/api/tickets/{id}"], paths);
    }

    [Fact]
    public void Development_shortcuts_are_refused_in_production()
    {
        using var production = new WebApplicationFactory<OpsAgent.Api.ApiMarker>().WithWebHostBuilder(b => b.UseSetting("environment", "Production").UseSetting("Auth:Mode", "Development"));
        var error = Assert.ThrowsAny<Exception>(() => production.CreateClient());
        Assert.Contains("only allowed in the Development environment", error.ToString());
    }
}
