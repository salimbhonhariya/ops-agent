using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OpsAgent.Shared;

namespace OpsAgent.Tests;

public sealed class McpTests : IDisposable
{
    private static readonly string[] ReadOnlyTools = ["get_claim", "get_claim_attachment", "get_document", "get_document_metadata", "get_policy", "get_policy_history", "get_ticket", "list_claims", "search_documents"];
    private static readonly string[] AllTools = [.. ((string[])["create_ticket", .. ReadOnlyTools, "set_document_status", "settle_claim", "submit_claim"]).Order(StringComparer.Ordinal)];
    private static readonly Dictionary<string, object?> NewTicket = new() { ["title"] = "New laptop", ["description"] = "Broken" };

    private readonly ApiFactory _api = new();
    private readonly McpFactory _mcp;
    public McpTests() => _mcp = new McpFactory(_api, entra: true);
    public void Dispose() { _mcp.Dispose(); _api.Dispose(); }

    private static async Task<string[]> NamesAsync(McpClient client) => [.. (await client.ListToolsAsync()).Select(t => t.Name).Order(StringComparer.Ordinal)];
    private static string Text(CallToolResult r) => string.Concat(r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private async Task<HttpResponseMessage> PostAsync(string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _mcp.CreateClient().SendAsync(request);
    }

    // ---------- Remote: Streamable HTTP ----------

    [Fact]
    public async Task Without_a_token_the_server_says_where_to_sign_in()
    {
        var response = await PostAsync(null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("https://mcp.example.com/.well-known/oauth-protected-resource", response.Headers.WwwAuthenticate.ToString());

        var client = _mcp.CreateClient(new() { BaseAddress = new Uri("https://mcp.example.com") });
        var metadata = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-protected-resource")).RootElement;
        Assert.Equal("https://mcp.example.com/mcp", metadata.GetProperty("resource").GetString());
        Assert.Equal("api://test-tenant/mcp/mcp.read", metadata.GetProperty("scopes_supported")[0].GetString());
    }

    [Fact]
    public async Task Tokens_for_someone_else_expired_or_without_permission_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(McpFactory.Token([AppRoles.McpRead], audience: "another-app"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(McpFactory.Token([AppRoles.McpRead], issuer: "https://login.microsoftonline.com/other/v2.0"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(McpFactory.Token([AppRoles.McpRead], expires: DateTime.UtcNow.AddHours(-1)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(McpFactory.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(McpFactory.Token(scopes: "other.scope", name: "alice"))).StatusCode);
        Assert.True((await PostAsync(McpFactory.Token([AppRoles.McpRead]))).IsSuccessStatusCode);
    }

    [Fact]
    public async Task A_read_only_caller_neither_sees_nor_can_call_actions()
    {
        await using var client = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpRead]));
        Assert.Equal(ReadOnlyTools, await NamesAsync(client));
        await Assert.ThrowsAnyAsync<McpException>(async () => await client.CallToolAsync("create_ticket", NewTicket));
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task An_app_needs_a_named_approval_for_actions()
    {
        await using var client = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpRead, AppRoles.McpAct]));
        Assert.Equal(AllTools, await NamesAsync(client));

        var refused = await client.CallToolAsync("create_ticket", NewTicket);
        Assert.True(refused.IsError);
        Assert.Contains("approval", Text(refused));
        Assert.Empty(await _api.AuditAsync());

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "create_ticket").WithMeta(Approval.Meta());
        Assert.NotEqual(true, (await tool.CallAsync(NewTicket)).IsError);
        await tool.CallAsync(NewTicket); // same key: no second ticket
        var entry = Assert.Single(await _api.AuditAsync());
        Assert.Equal(("alice", "sam", "run/1"), (entry.RequestedBy, entry.ApprovedBy, entry.ApprovalId));
    }

    [Fact]
    public async Task A_person_needs_both_the_scope_and_the_role_for_actions()
    {
        await using var scopeOnly = await _mcp.ConnectAsync(McpFactory.Token(scopes: "mcp.read mcp.act", name: "alice"));
        Assert.Equal(ReadOnlyTools, await NamesAsync(scopeOnly));
        await using var roleOnly = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpAct], "mcp.read", "alice"));
        Assert.Equal(ReadOnlyTools, await NamesAsync(roleOnly));

        await using var both = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpAct], "mcp.read mcp.act", "alice@example.com"));
        // A signed-in person can't pretend to be someone else.
        var tool = (await both.ListToolsAsync()).Single(t => t.Name == "create_ticket").WithMeta(Approval.Meta());
        await tool.CallAsync(NewTicket);
        Assert.Equal("alice@example.com", Assert.Single(await _api.AuditAsync()).RequestedBy);
    }

    [Fact]
    public async Task The_callers_token_is_not_passed_on_to_the_api()
    {
        await using var client = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpRead]));
        var result = await client.CallToolAsync("search_documents", new Dictionary<string, object?> { ["query"] = "vpn" });
        Assert.Equal("vpn-access", result.StructuredContent!.Value.GetProperty("sources")[0].GetProperty("documentId").GetString());
        Assert.All(_mcp.Recorder.Authorization, Assert.Null);
        Assert.NotEmpty(_mcp.Recorder.Authorization);
    }

    [Fact]
    public async Task Tools_describe_themselves_and_only_lookups_are_marked_read_only()
    {
        await using var client = await _mcp.ConnectAsync(McpFactory.Token([AppRoles.McpRead, AppRoles.McpAct]));
        foreach (var tool in (await client.ListToolsAsync()).Select(t => t.ProtocolTool))
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
            Assert.NotNull(tool.OutputSchema);
            Assert.Equal(ReadOnlyTools.Contains(tool.Name), tool.Annotations?.ReadOnlyHint);
            var inputs = tool.InputSchema.GetProperty("properties").EnumerateObject().ToList();
            Assert.DoesNotContain(inputs, p => p.Name is "context" or "ct" or "api");
            Assert.All(inputs, p => Assert.True(p.Value.TryGetProperty("description", out _), $"{tool.Name}.{p.Name}"));
        }
    }

    // ---------- Local: stdio, with the real program as a child process ----------

    public static string ServerDll => Path.Combine(AppContext.BaseDirectory, "OpsAgent.McpServer.dll");

    private static Task<McpClient> StartLocalAsync(string apiUrl, bool actions = false) => McpClient.CreateAsync(new StdioClientTransport(new()
    {
        Command = "dotnet", Arguments = [ServerDll, "--stdio"],
        EnvironmentVariables = new Dictionary<string, string?> { ["Api__BaseUrl"] = apiUrl, ["Mcp__EnableActions"] = actions ? "true" : null },
    }));

    [Fact]
    public async Task Stdio_lists_tools_and_explains_when_the_api_is_not_running()
    {
        await using var client = await StartLocalAsync("http://127.0.0.1:9");
        Assert.Equal(ReadOnlyTools, await NamesAsync(client));
        var result = await client.CallToolAsync("search_documents", new Dictionary<string, object?> { ["query"] = "vpn" });
        Assert.True(result.IsError);
        Assert.Contains("Check that it's running", Text(result));
    }

    [Fact]
    public async Task Stdio_calls_the_local_api_and_names_the_local_user()
    {
        _api.UseKestrel(0);
        _api.StartServer();
        await using var client = await StartLocalAsync(_api.ClientOptions.BaseAddress.ToString(), actions: true);
        Assert.Equal(AllTools, await NamesAsync(client));
        var found = await client.CallToolAsync("get_document_metadata", new Dictionary<string, object?> { ["documentId"] = "vpn-access" });
        Assert.Equal("Network Team", found.StructuredContent!.Value.GetProperty("owner").GetString());
        Assert.NotEqual(true, (await client.CallToolAsync("create_ticket", NewTicket)).IsError);
        Assert.Contains("local MCP client", Assert.Single(await _api.AuditAsync()).RequestedBy);
    }
}
