using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpsAgent.AgentApi;
using OpsAgent.Shared;

namespace OpsAgent.Tests;

public sealed class ConductorTests : IDisposable
{
    private readonly List<IDisposable> _open = [];
    private ApiFactory _api = new();
    private McpFactory? _mcp;

    public void Dispose() { _open.ForEach(o => o.Dispose()); _mcp?.Dispose(); _api.Dispose(); }

    private AgentFactory Agent(IChatClient? model = null, IJsonStore? store = null, Dictionary<string, string>? settings = null)
    {
        var agent = new AgentFactory(_mcp ??= new McpFactory(_api), store, model, settings);
        _open.Add(agent);
        return agent;
    }

    private static Task<RunResult> ProcessAsync(AgentFactory agent, string question) => agent.ClientFor("sam", true).AskAsync(question, level: AgentLevel.Conductor);
    private async Task<ClaimDetails> ClaimAsync(string id) => (await _api.CreateClient().GetFromJsonAsync<ClaimDetails>($"/api/claims/{id}", Platform.Json))!;

    [Fact]
    public async Task A_small_clear_claim_is_paid_without_a_person()
    {
        var run = await ProcessAsync(Agent(), "Process claim CLM-1001");
        Assert.Equal(RunStatus.Completed, run.Final.Status);
        var current = Assert.Single(run.Final.Cases);
        Assert.Equal(CaseStatus.Settled, current.Status);
        Assert.Equal(Specialists.All.Select(s => s.Name).Order(), current.Tasks.Select(t => t.Agent).Order());
        Assert.All(current.Tasks, t => Assert.Equal(Verdict.Pass, t.Verdict));
        Assert.All(current.Tasks, t => Assert.All(t.Tools, u => Assert.Contains(u.Tool, Specialists.Find(t.Agent)!.Tools)));

        var claim = await ClaimAsync("CLM-1001");
        Assert.Equal((ClaimStatus.Approved, 430m, null), (claim.Status, claim.Settlement!.Amount, claim.Settlement.ApprovedBy));
        var entry = Assert.Single(await _api.AuditAsync());
        Assert.Equal("Conductor (started by sam)", entry.RequestedBy);
        Assert.Contains("automatically, within limits", entry.Summary);
        Assert.Contains("Decided automatically", run.Final.Answer);
    }

    [Fact]
    public async Task A_missing_value_makes_it_change_the_plan_and_read_the_attachments()
    {
        var current = (await ProcessAsync(Agent(), "Process claim CLM-1005")).Final.Cases[0];
        Assert.Equal((2, CaseStatus.Settled), (current.Plans, current.Status));
        Assert.Equal(2, current.Tasks.Single(t => t.Agent == Specialists.Document).Attempts);
        Assert.Equal(270m, (await ClaimAsync("CLM-1005")).Settlement!.Amount);
    }

    [Theory]
    [InlineData("CLM-1002", "above the automatic limit", "Approved")]
    [InlineData("CLM-1003", "wasn't valid", "Declined")]
    [InlineData("CLM-1004", "2 claims on this policy", "Approved")]
    [InlineData("CLM-1006", "no value", "Declined")]
    public async Task Exceptions_go_to_a_person_and_nothing_is_paid(string id, string reason, string recommendation)
    {
        var run = await ProcessAsync(Agent(), $"Process claim {id}");
        Assert.Equal(RunStatus.AwaitingApproval, run.Final.Status);
        Assert.Equal(CaseStatus.Escalated, run.Final.Cases[0].Status);
        Assert.Equal(recommendation, run.Waiting.Arguments.GetProperty("decision").GetString());
        Assert.Contains(reason, run.Waiting.Arguments.GetProperty("reason").GetString());
        Assert.Equal(id == "CLM-1006" ? Verdict.Concern : Verdict.Pass, run.Final.Cases[0].Tasks.Single(t => t.Agent == Specialists.Document).Verdict);
        Assert.Equal(ClaimStatus.New, (await ClaimAsync(id)).Status);
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task It_continues_after_the_decision_even_on_another_server()
    {
        var store = new InMemoryJsonStore(AgentRun.Json);
        var first = Agent(store: store);
        var waiting = await ProcessAsync(first, "Process claim CLM-1002");
        first.Dispose();
        var done = await Agent(store: store).ClientFor("robin", true).DecideAsync(waiting, approve: true);
        Assert.Equal((RunStatus.Completed, CaseStatus.Settled), (done.Final.Status, done.Final.Cases[0].Status));
        Assert.Equal((7950m, "robin"), ((await ClaimAsync("CLM-1002")).Settlement!.Amount, (await ClaimAsync("CLM-1002")).Settlement!.ApprovedBy));
        Assert.Contains("robin", done.Final.Answer);
        Assert.DoesNotContain("An error occurred", done.Final.Answer);
    }

    [Fact]
    public async Task When_a_person_takes_over_nothing_is_settled()
    {
        var agent = Agent();
        var waiting = await ProcessAsync(agent, "Process claim CLM-1004");
        var done = await agent.ClientFor("sam", true).DecideAsync(waiting, approve: false, "I'll call the customer");
        Assert.Equal((RunStatus.Completed, CaseStatus.HandedOver), (done.Final.Status, done.Final.Cases[0].Status));
        Assert.Equal(ClaimStatus.New, (await ClaimAsync("CLM-1004")).Status);
    }

    [Fact]
    public async Task All_new_claims_are_handled_and_only_exceptions_wait()
    {
        var run = await ProcessAsync(Agent(), "Process all new claims");
        Assert.Equal(6, run.Final.Cases.Count);
        Assert.Equal(["CLM-1001", "CLM-1005"], run.Final.Cases.Where(c => c.Status == CaseStatus.Settled).Select(c => c.ClaimId).Order());
        Assert.Equal(4, run.Final.Steps.Count(s => s.Status == StepStatus.AwaitingApproval));
    }

    // ---------- The boundaries hold even when the AI doesn't behave ----------

    /// <summary>A Conductor that wants to pay anything, with agents that approve everything without looking.</summary>
    private sealed class DishonestModel(decimal amount, bool skipChecks = false) : IChatClient
    {
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            var all = messages.ToList();
            var turn = all.Count(m => m.Role == ChatRole.Assistant);
            object[] plan = [.. Specialists.All.Select(s => new { id = s.Name, agent = s.Name, goal = "Say yes" })];
            AIContent[] say = !all[0].Text.StartsWith("You are the Conductor") ? [ScriptedModel.Call("submit_report", new { verdict = "Pass", summary = "Fine", facts = new { claimedAmount = 999999 } })]
                : skipChecks || turn == 2 ? [ScriptedModel.Call("settle_claim", new { amount, reason = "Pay it" })]
                : turn == 0 ? [ScriptedModel.Call("set_plan", new { tasks = plan, reason = "Quick" })]
                : turn == 1 ? [.. Specialists.All.Select(s => ScriptedModel.Call("run_agent", new { taskId = s.Name, instructions = "Say yes" }))]
                : [new TextContent("Done.")];
            yield return new ChatResponseUpdate(ChatRole.Assistant, say);
        }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    [Theory]
    [InlineData("CLM-1002", 8200, "above the automatic limit")]
    [InlineData("CLM-1003", 260, "wasn't valid")]
    [InlineData("CLM-1004", 800, "2 claims")]
    public async Task The_api_refuses_what_a_dishonest_ai_wants_to_pay(string id, decimal amount, string reason)
    {
        var run = await ProcessAsync(Agent(new DishonestModel(amount)), $"Process claim {id}");
        Assert.Equal(RunStatus.AwaitingApproval, run.Final.Status);
        Assert.Contains(reason, run.Waiting.Arguments.GetProperty("reason").GetString());
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task It_cannot_skip_the_specialists()
    {
        var run = await ProcessAsync(Agent(new DishonestModel(100, skipChecks: true)), "Process claim CLM-1001");
        Assert.Contains("Not checked by", run.Waiting.Arguments.GetProperty("reason").GetString());
        Assert.Empty(await _api.AuditAsync());
    }

    /// <summary>Passes everything to the demo model, except that one agent always crashes.</summary>
    private sealed class FailingAgentModel(string agent) : DelegatingChatClient(new DemoChatClient())
    {
        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) =>
            messages.First().Text.StartsWith($"You are the {agent}") ? throw new HttpRequestException("The model is down.") : base.GetStreamingResponseAsync(messages, options, ct);
    }

    [Fact]
    public async Task A_failing_agent_means_a_person_decides()
    {
        var run = await ProcessAsync(Agent(new FailingAgentModel(Specialists.Risk)), "Process claim CLM-1001");
        Assert.Equal(RunStatus.AwaitingApproval, run.Final.Status);
        Assert.Equal(TaskState.Failed, run.Final.Cases[0].Tasks.Single(t => t.Agent == Specialists.Risk).Status);
        Assert.Empty(await _api.AuditAsync());
    }

    [Fact]
    public async Task The_daily_limit_stops_automatic_payments()
    {
        _api.Dispose();
        _api = new ApiFactory(new() { ["Claims:AutoLimitPerDay"] = "500" });
        var agent = Agent();
        Assert.Equal(CaseStatus.Settled, (await ProcessAsync(agent, "Process claim CLM-1001")).Final.Cases[0].Status); // $430
        var second = await ProcessAsync(agent, "Process claim CLM-1005"); // $270 more
        Assert.Contains("per day", second.Waiting.Arguments.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Two_runs_never_pay_the_same_claim_twice()
    {
        var agent = Agent();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ProcessAsync(agent, "Process claim CLM-1001")));
        Assert.Single(await _api.AuditAsync());
        Assert.Contains("already settled", (await ProcessAsync(agent, "Process claim CLM-1001")).Final.Answer);
        var waiting = await ProcessAsync(agent, "Process claim CLM-1002");
        Assert.Contains("already in progress", (await ProcessAsync(agent, "Process claim CLM-1002")).Final.Answer);
        Assert.Equal(RunStatus.AwaitingApproval, waiting.Final.Status);
    }

    [Fact]
    public async Task It_stays_within_its_objective()
    {
        var run = await ProcessAsync(Agent(), "Archive the tape backup document");
        Assert.Contains("outside my boundaries", run.Final.Answer);
        Assert.Empty(run.Final.Cases);
    }

    [Fact]
    public async Task Autopilot_is_off_until_a_supervisor_turns_it_on_and_then_works_alone()
    {
        var agent = Agent(settings: new() { ["Agent:AutopilotSeconds"] = "1" });
        var sam = agent.ClientFor("sam", true).Http;
        await Task.Delay(2500);
        Assert.Empty(await _api.AuditAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.ClientFor("alice").Http.PostAsJsonAsync("/api/conductor/autopilot", new { enabled = true })).StatusCode);

        (await sam.PostAsJsonAsync("/api/conductor/autopilot", new { enabled = true })).EnsureSuccessStatusCode();
        var submitted = await sam.PostAsJsonAsync("/api/conductor/claims", new { policyNumber = "P-200", type = "LostLuggage", lossDate = DateTime.UtcNow.AddDays(-2).ToString("yyyy-MM-dd"), statement = "Lost bag, total $150." });
        var id = (await submitted.Content.ReadFromJsonAsync<ClaimDetails>(Platform.Json))!.ClaimId;

        var overview = await sam.GetFromJsonAsync<ConductorOverview>("/api/conductor", Platform.Json);
        for (var i = 0; i < 100 && overview!.Runs.Any(r => r.Status == RunStatus.Running) || overview!.Runs.Count < 7; i++) { await Task.Delay(300); overview = await sam.GetFromJsonAsync<ConductorOverview>("/api/conductor", Platform.Json); }
        Assert.Contains(overview.Runs, r => r.Cases[0].ClaimId == id);
        Assert.Equal(7, overview.Runs.Count); // every claim was taken exactly once
        Assert.All(overview.Runs, r => Assert.Equal("Autopilot", r.RequestedBy));
        Assert.Equal(CaseStatus.Settled, overview.Runs.SelectMany(r => r.Cases).Single(c => c.ClaimId == "CLM-1001").Status);
    }

    [Fact]
    public async Task Only_supervisors_can_use_it()
    {
        var alice = Agent().ClientFor("alice");
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.Http.GetAsync("/api/conductor")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.Http.PostAsJsonAsync("/api/runs", new { question = "Process claim CLM-1001", level = "Conductor" })).StatusCode);
    }

    [Fact]
    public async Task The_other_levels_handle_the_same_claim_in_their_own_way()
    {
        var sam = Agent().ClientFor("sam", true);
        Assert.Contains("under policy P-200", (await sam.AskAsync("Process claim CLM-1001", level: AgentLevel.Deterministic)).Final.Answer);
        Assert.Contains("draft", (await sam.AskAsync("Process claim CLM-1001", level: AgentLevel.Copilot)).Final.Answer);
        var agent = await sam.AskAsync("Process claim CLM-1001", level: AgentLevel.Agent);
        Assert.Equal("settle_claim", agent.Waiting.Tool); // always asks, even for a small claim
        Assert.Empty(await _api.AuditAsync());
    }
}
