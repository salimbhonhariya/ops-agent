using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using OpsAgent.AgentApi;
using OpsAgent.Shared;

namespace OpsAgent.Tests;

public sealed class AgentTests : IDisposable
{
    private const string TicketQuestion = "How do I get a replacement laptop? Please open a ticket for me.";
    private readonly ApiFactory _api = new();
    private readonly McpFactory _mcp;
    private readonly List<IDisposable> _agents = [];

    public AgentTests() => _mcp = new McpFactory(_api);
    public void Dispose() { _agents.ForEach(a => a.Dispose()); _mcp.Dispose(); _api.Dispose(); }

    private AgentFactory Agent(IChatClient? model = null, IJsonStore? store = null, Dictionary<string, string>? settings = null)
    {
        var agent = new AgentFactory(_mcp, store, model, settings);
        _agents.Add(agent);
        return agent;
    }

    private static AIContent[] Say(string text) => [new TextContent(text)];

    [Fact]
    public async Task Plans_several_lookups_and_answers_with_citations()
    {
        var run = await Agent().ClientFor("alice").AskAsync("Who is the owner of the VPN guide and why does the VPN disconnect?");
        Assert.Equal(RunStatus.Completed, run.Final.Status);
        Assert.Equal(["search_documents", "get_document_metadata"], run.Final.Steps.Select(s => s.Tool));
        Assert.True(run.Final.Grounded);
        Assert.All(run.Final.Citations, c => Assert.Contains($"[{c.Number}]", run.Final.Answer));
        Assert.Contains(run.Events, e => e.Type == "delta");
        Assert.Equal(2, run.Final.Plans.Count);
    }

    [Fact]
    public async Task An_action_waits_for_a_supervisor_and_then_runs_once()
    {
        var agent = Agent();
        var waiting = await agent.ClientFor("alice").AskAsync(TicketQuestion);
        Assert.Equal(RunStatus.AwaitingApproval, waiting.Final.Status);
        Assert.Equal("create_ticket", waiting.Waiting.Tool);
        Assert.Empty(await _api.AuditAsync()); // nothing has happened yet

        Assert.Equal(HttpStatusCode.Forbidden, (await agent.ClientFor("alice").DecideRawAsync(waiting.Final.Id, waiting.Waiting.CallId, true)).StatusCode);
        Assert.Empty(await _api.AuditAsync());

        var sam = agent.ClientFor("sam", supervisor: true);
        Assert.Single((await sam.Http.GetFromJsonAsync<List<RunView>>("/api/approvals", Platform.Json))!);
        var done = await sam.DecideAsync(waiting, approve: true);
        Assert.Equal(RunStatus.Completed, done.Final.Status);
        Assert.Contains("TKT-", done.Final.Answer);
        Assert.Empty((await sam.Http.GetFromJsonAsync<List<RunView>>("/api/approvals", Platform.Json))!);

        var entry = Assert.Single(await _api.AuditAsync());
        Assert.Equal(("alice", "sam"), (entry.RequestedBy, entry.ApprovedBy));
        Assert.StartsWith(waiting.Final.Id, entry.ApprovalId);

        // The person who asked can see the result.
        var view = await agent.ClientFor("alice").Http.GetFromJsonAsync<RunView>($"/api/runs/{waiting.Final.Id}", Platform.Json);
        Assert.Equal(done.Final.Answer, view!.Answer);
    }

    [Fact]
    public async Task A_declined_action_never_runs()
    {
        var agent = Agent();
        var waiting = await agent.ClientFor("alice").AskAsync("Archive the tape backup document");
        var done = await agent.ClientFor("sam", true).DecideAsync(waiting, approve: false, "Still needed for the audit");
        Assert.Equal(RunStatus.Completed, done.Final.Status);
        Assert.Contains("Still needed for the audit", done.Final.Answer);
        Assert.Equal(StepStatus.Rejected, done.Final.Steps.Last().Status);
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task Simultaneous_approvals_act_once()
    {
        var agent = Agent();
        var waiting = await agent.ClientFor("alice").AskAsync(TicketQuestion);
        var sam = agent.ClientFor("sam", true);
        var all = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => sam.DecideRawAsync(waiting.Final.Id, waiting.Waiting.CallId, true)));
        Assert.Single(all, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(9, all.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        await AgentClient.ReadAsync(all.Single(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Single(await _api.AuditAsync());
    }

    [Fact]
    public async Task A_waiting_run_survives_a_restart_and_can_continue_on_another_replica()
    {
        var store = new InMemoryJsonStore(AgentRun.Json);
        var first = Agent(store: store);
        var waiting = await first.ClientFor("alice").AskAsync(TicketQuestion);
        first.Dispose();

        var done = await Agent(store: store).ClientFor("sam", true).DecideAsync(waiting, approve: true);
        Assert.Equal(RunStatus.Completed, done.Final.Status);
        Assert.True(done.Final.Grounded); // sources found before the restart are still known
        Assert.Single(await _api.AuditAsync());
    }

    [Fact]
    public async Task Two_actions_in_one_step_both_need_a_decision()
    {
        var model = new ScriptedModel(
            _ => [ScriptedModel.Call("create_ticket", new { title = "One", description = "d" }, "a"), ScriptedModel.Call("create_ticket", new { title = "Two", description = "d" }, "b")],
            _ => Say("Done."));
        var agent = Agent(model);
        var waiting = await agent.ClientFor("alice").AskAsync("Two tickets please");
        var sam = agent.ClientFor("sam", true);
        var partial = await sam.DecideRawAsync(waiting.Final.Id, "a", true);
        Assert.Equal(RunStatus.AwaitingApproval, (await partial.Content.ReadFromJsonAsync<RunView>(Platform.Json))!.Status);
        Assert.Empty(await _api.AuditAsync());
        await AgentClient.ReadAsync(await sam.DecideRawAsync(waiting.Final.Id, "b", false));
        Assert.Contains("One", Assert.Single(await _api.AuditAsync()).Summary);
    }

    [Fact]
    public async Task With_self_approval_off_someone_else_has_to_approve()
    {
        var agent = Agent(settings: new() { ["Agent:AllowSelfApproval"] = "false" });
        var waiting = await agent.ClientFor("sam", true).AskAsync(TicketQuestion);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.ClientFor("sam", true).DecideRawAsync(waiting.Final.Id, waiting.Waiting.CallId, true)).StatusCode);
        Assert.Equal(RunStatus.Completed, (await agent.ClientFor("robin", true).DecideAsync(waiting, true)).Final.Status);
    }

    [Fact]
    public async Task Invented_citations_are_removed()
    {
        var agent = Agent(new ScriptedModel(_ => [ScriptedModel.Call("search_documents", new { query = "password rules", top = 1 })], _ => Say("At least 14 characters [1]. Also this [7].")));
        var run = await agent.ClientFor("alice").AskAsync("Password length?");
        Assert.Equal("At least 14 characters [1]. Also this.", run.Final.Answer);
        Assert.Equal("password-policy", Assert.Single(run.Final.Citations).DocumentId);

        var memory = await Agent(new ScriptedModel(_ => Say("From memory."))).ClientFor("alice").AskAsync("Password length?");
        Assert.False(memory.Final.Grounded);
    }

    [Fact]
    public async Task Unknown_tools_bad_arguments_and_endless_loops_are_handled()
    {
        var model = new ScriptedModel(_ => [ScriptedModel.Call("delete_everything", new { })], _ => [ScriptedModel.Call("get_document", new { documentId = "nope" })], _ => Say("Sorry."));
        var run = await Agent(model).ClientFor("alice").AskAsync("Hi");
        Assert.Equal(RunStatus.Completed, run.Final.Status);
        Assert.All(run.Final.Steps, s => Assert.Equal(StepStatus.Failed, s.Status));
        Assert.Contains("no document 'nope'", run.Final.Steps[1].Result!.Replace("\\u0027", "'"));

        var loop = new ScriptedModel(_ => [ScriptedModel.Call("search_documents", new { query = "vpn" })]);
        var stopped = await Agent(loop).ClientFor("alice").AskAsync("Hi");
        Assert.Equal(RunStatus.Failed, stopped.Final.Status);
        Assert.Equal(8, loop.Seen.Count);
    }

    [Fact]
    public async Task People_cannot_see_each_others_runs()
    {
        var agent = Agent();
        var run = await agent.ClientFor("alice").AskAsync("What are the password rules?");
        var mallory = agent.ClientFor("mallory");
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.Http.GetAsync($"/api/runs/{run.Final.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await mallory.Http.PostAsJsonAsync("/api/runs", new { question = "And then?", previousRunId = run.Final.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await mallory.Http.GetAsync("/api/approvals")).StatusCode);
    }

    [Fact]
    public async Task Follow_up_questions_remember_the_conversation()
    {
        var model = new ScriptedModel(_ => Say("Answer one."), _ => Say("Answer two."), _ => Say("Answer three."));
        var alice = Agent(model).ClientFor("alice");
        var one = await alice.AskAsync("First");
        var two = await alice.AskAsync("Second", one.Final.Id);
        await alice.AskAsync("Third", two.Final.Id);
        Assert.Equal(["First", "Answer one.", "Second", "Answer two.", "Third"], model.Seen[2].Skip(1).Select(m => m.Text));
    }

    [Fact]
    public async Task Changes_from_other_websites_are_refused()
    {
        var response = await Agent().CreateClient().PostAsJsonAsync("/api/runs", new { question = "Hi" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_agent_also_works_over_stdio()
    {
        _api.UseKestrel(0);
        _api.StartServer();
        var agent = new AgentFactory(null, settings: new()
        {
            ["Mcp:Transport"] = "Stdio", ["Mcp:ApiBaseUrl"] = _api.ClientOptions.BaseAddress.ToString(),
            ["Mcp:Arguments:0"] = McpTests.ServerDll, ["Mcp:Arguments:1"] = "--stdio",
        });
        _agents.Add(agent);
        var waiting = await agent.ClientFor("alice").AskAsync(TicketQuestion);
        Assert.Equal(RunStatus.Completed, (await agent.ClientFor("sam", true).DecideAsync(waiting, true)).Final.Status);
        Assert.Equal("sam", Assert.Single(await _api.AuditAsync()).ApprovedBy);
    }

    [Fact]
    public async Task A_missing_tool_server_gives_a_clear_failure()
    {
        var agent = new AgentFactory(null, settings: new() { ["Mcp:Url"] = "http://127.0.0.1:9/mcp" });
        _agents.Add(agent);
        Assert.Equal(HttpStatusCode.BadGateway, (await agent.ClientFor("alice").Http.GetAsync("/api/tools")).StatusCode);
        Assert.Equal(RunStatus.Failed, (await agent.ClientFor("alice").AskAsync("Hi")).Final.Status);
    }

    [Fact]
    public void Production_refuses_unsafe_settings()
    {
        using var production = new WebApplicationFactory<AgentMarker>().WithWebHostBuilder(b => b.UseSetting("environment", "Production")
            .UseSetting("Auth:Mode", "EasyAuth").UseSetting("Ai:Endpoint", "https://ai.example.com").UseSetting("Mcp:Url", "http://mcp/mcp"));
        Assert.Contains("Mcp must use HTTPS with a scope", Assert.ThrowsAny<Exception>(() => production.CreateClient()).ToString());
    }

    // ---------- The real model client, against a stand-in for the Azure endpoint ----------

    private sealed class FakeCredential : TokenCredential
    {
        public List<string> Scopes { get; } = [];
        public override AccessToken GetToken(TokenRequestContext c, CancellationToken ct) { Scopes.AddRange(c.Scopes); return new("test-token", DateTimeOffset.UtcNow.AddHours(1)); }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext c, CancellationToken ct) => new(GetToken(c, ct));
    }

    private sealed class FakeAzure : HttpMessageHandler
    {
        public List<(Uri Url, string? Auth, JsonElement Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(), JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement));
            static string Event(object o) => $"event: {JsonSerializer.SerializeToElement(o).GetProperty("type").GetString()}\ndata: {JsonSerializer.Serialize(o)}\n\n";
            static object Response(string status, params object[] output) => new { id = "resp_1", @object = "response", created_at = 1, status, model = "chat", output, parallel_tool_calls = true, tools = Array.Empty<object>(), tool_choice = "auto" };
            object item = Requests.Count == 1
                ? new { type = "function_call", id = "fc_1", call_id = "call_1", name = "search_documents", arguments = """{"query":"password rules","top":1}""", status = "completed" }
                : new { type = "message", id = "msg_1", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = "14 characters [1].", annotations = Array.Empty<object>() } } };
            var body = Event(new { type = "response.created", sequence_number = 0, response = Response("in_progress") })
                + Event(new { type = "response.output_item.added", sequence_number = 1, output_index = 0, item });
            if (Requests.Count > 1) body += Event(new { type = "response.output_text.delta", sequence_number = 2, item_id = "msg_1", output_index = 0, content_index = 0, delta = "14 characters [1]." });
            body += Event(new { type = "response.output_item.done", sequence_number = 3, output_index = 0, item })
                + Event(new { type = "response.completed", sequence_number = 4, response = Response("completed", item) });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
        }
    }

    [Fact]
    public async Task The_azure_client_uses_the_responses_api_with_entra_tokens_and_sends_tool_results_back()
    {
        var azure = new FakeAzure();
        var credential = new FakeCredential();
        var model = Models.CreateAzure(new AiOptions { Endpoint = "https://ai.example.com/" }, credential, new HttpClientPipelineTransport(new HttpClient(azure)));
        var run = await Agent(model).ClientFor("alice").AskAsync("Password length?");

        Assert.Equal("14 characters [1].", run.Final.Answer);
        Assert.True(run.Final.Grounded);
        Assert.Equal(["https://ai.azure.com/.default"], credential.Scopes.Distinct());
        Assert.All(azure.Requests, r =>
        {
            Assert.Equal("https://ai.example.com/openai/v1/responses", r.Url.ToString());
            Assert.Equal("Bearer test-token", r.Auth);
            Assert.False(r.Body.GetProperty("store").GetBoolean());
            Assert.Equal("low", r.Body.GetProperty("reasoning").GetProperty("effort").GetString());
            Assert.Equal(13, r.Body.GetProperty("tools").GetArrayLength());
        });
        var input = azure.Requests[1].Body.GetProperty("input").EnumerateArray().ToList();
        Assert.Equal("call_1", input.Single(i => i.GetProperty("type").GetString() == "function_call").GetProperty("call_id").GetString());
        var output = input.Single(i => i.GetProperty("type").GetString() == "function_call_output").GetProperty("output").ToString();
        Assert.Contains("\"citation\":1", output);
    }
}
