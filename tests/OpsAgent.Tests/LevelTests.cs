using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using OpsAgent.AgentApi;

namespace OpsAgent.Tests;

public sealed class LevelTests : IDisposable
{
    private const string Request = "My laptop is broken. How do I get a new one? Please open a ticket.";
    private readonly ApiFactory _api = new();
    private readonly McpFactory _mcp;
    private readonly List<AgentFactory> _agents = [];

    public LevelTests() => _mcp = new McpFactory(_api);
    public void Dispose() { _agents.ForEach(a => a.Dispose()); _mcp.Dispose(); _api.Dispose(); }

    private AgentClient Alice(IChatClient? model = null)
    {
        _agents.Add(new AgentFactory(_mcp, model: model));
        return _agents[^1].ClientFor("alice");
    }

    [Fact]
    public async Task Deterministic_never_uses_the_model_and_repeats_itself_exactly()
    {
        var model = new ScriptedModel(_ => throw new InvalidOperationException("The model must not be used."));
        var alice = Alice(model);
        var first = await alice.AskAsync(Request, level: AgentLevel.Deterministic);
        var second = await alice.AskAsync(Request, level: AgentLevel.Deterministic);
        Assert.Equal(RunStatus.Completed, first.Final.Status);
        Assert.Equal(first.Final.Answer, second.Final.Answer);
        Assert.Equal(0, first.Final.ModelCalls);
        Assert.Empty(model.Seen);
        Assert.True(first.Final.Grounded);
        Assert.Contains("no rule", first.Final.Answer);
        Assert.Empty(await _api.AuditAsync());
    }

    [Theory]
    [InlineData("Who is the owner of the password policy?", "Owner: Security Team", "search_documents,get_document_metadata")]
    [InlineData("What about TKT-0123456789?", "no ticket with that number", "get_ticket")]
    [InlineData("zzz qqq", "No document matches", "search_documents")]
    public async Task Deterministic_follows_its_rules(string question, string answer, string tools)
    {
        var run = await Alice().AskAsync(question, level: AgentLevel.Deterministic);
        Assert.Contains(answer, run.Final.Answer);
        Assert.Equal(tools, string.Join(',', run.Final.Steps.Select(s => s.Tool)));
    }

    [Fact]
    public async Task Copilot_writes_from_the_sources_but_gets_no_tools()
    {
        // Even a model that tries to act can't: no call is carried out.
        var model = new ScriptedModel(_ => [new TextContent("Give your asset number [1]. Draft: ..."), ScriptedModel.Call("create_ticket", new { title = "x", description = "x" })]);
        var run = await Alice(model).AskAsync(Request, level: AgentLevel.Copilot);
        Assert.Equal(RunStatus.Completed, run.Final.Status);
        Assert.Equal((1, true), (run.Final.ModelCalls, run.Final.Grounded));
        Assert.Equal([0], model.ToolsOffered);
        Assert.Contains("laptop-replacement", model.Seen[0][^1].Text);
        Assert.Equal(["search_documents"], run.Final.Steps.Select(s => s.Tool));
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task Only_the_agent_asks_to_make_the_change()
    {
        var alice = Alice();
        var copilot = await alice.AskAsync(Request, level: AgentLevel.Copilot);
        Assert.Contains("draft", copilot.Final.Answer);
        Assert.Equal(RunStatus.Completed, copilot.Final.Status);
        var agent = await alice.AskAsync(Request, level: AgentLevel.Agent);
        Assert.Equal("create_ticket", agent.Waiting.Tool);
        Assert.Equal(AgentLevel.Agent, (await alice.AskAsync(Request)).Final.Level); // the default
    }

    [Fact]
    public async Task An_unknown_level_is_refused()
    {
        var http = Alice().Http;
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/runs", new { question = "Hi", level = "Psychic" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/runs", new { question = "Hi", level = 9 })).StatusCode);
    }
}
