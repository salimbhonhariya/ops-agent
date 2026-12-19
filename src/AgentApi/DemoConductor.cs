using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace OpsAgent.AgentApi;

/// <summary>
/// The demo model's part as the Conductor and its specialists. It answers with the same tool
/// calls a real model would use, so everything around it runs for real.
/// </summary>
internal static partial class DemoConductor
{
    [GeneratedRegex(@"(?:\btotal\b[^$]*\$|\$(?=[\d.]+ in total))(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)] private static partial Regex Total();
    [GeneratedRegex(@"\bCLM-[0-9A-Z]+\b")] private static partial Regex Claim();

    private sealed record Done(string Tool, JsonElement Arguments, JsonElement Result);

    public static (string Text, List<(string Tool, object Arguments)> Calls)? Next(IReadOnlyList<ChatMessage> messages)
    {
        var role = messages[0].Text;
        if (!role.StartsWith("You are the ", StringComparison.Ordinal)) return null;
        var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToDictionary(r => r.CallId, r => JsonDocument.Parse(r.Result!.ToString()!).RootElement);
        var done = messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Where(c => results.ContainsKey(c.CallId))
            .Select(c => new Done(c.Name, JsonSerializer.SerializeToElement(c.Arguments), results[c.CallId])).ToList();
        if (role.StartsWith("You are the Conductor")) return Conduct(done);
        var instruction = messages[1].Text;
        var agent = Specialists.All.First(s => role.StartsWith($"You are the {s.Name}")).Name;
        return ("", Examine(agent, Claim().Match(instruction).Value, instruction, done));
    }

    private static (string, List<(string, object)>) Conduct(List<Done> done)
    {
        static (string, object) Run(string id, string instructions) => ("run_agent", new { taskId = id, instructions });
        static object[] Plan(string documents) =>
        [
            new { id = "documents", agent = Specialists.Document, goal = documents, dependsOn = Array.Empty<string>() },
            new { id = "coverage", agent = Specialists.Coverage, goal = "Check that the policy covers this loss", dependsOn = Array.Empty<string>() },
            new { id = "compliance", agent = Specialists.Compliance, goal = "Check the claims handling rules", dependsOn = Array.Empty<string>() },
            new { id = "risk", agent = Specialists.Risk, goal = "Look for signs of unusual risk", dependsOn = new[] { "documents", "coverage" } },
        ];

        if (done.LastOrDefault(d => d.Tool is "settle_claim" or "escalate") is { } outcome)
        {
            if (outcome.Result.TryGetProperty("personDecision", out _)) return ($"{Text(outcome.Result, "by")} took over this claim. Nothing was paid.", []);
            if (outcome.Result.TryGetProperty("settlement", out var s))
            {
                var by = Text(s, "approvedBy") is { Length: > 0 } person ? $"{person} decided" : "Decided automatically within the limits";
                return (Text(s, "decision") == "Approved" ? $"Approved and paid ${s.GetProperty("amount")}. {by}. {Text(s, "reason")}" : $"Declined. {by}. {Text(s, "reason")}", []);
            }
            return ($"The claim couldn't be settled: {Text(outcome.Result, "error")}", []);
        }

        var plans = done.Count(d => d.Tool == "set_plan");
        if (plans == 0) return ("", [("set_plan", new { tasks = Plan("Find the total value claimed"), reason = "Check documents, coverage and rules together, then risk" })]);

        var reports = done.Where(d => d.Tool == "run_agent" && d.Result.TryGetProperty("agent", out _)).GroupBy(d => Text(d.Arguments, "taskId")).ToDictionary(g => g.Key, g => g.Last().Result);
        if (reports.Count == 0) return ("", [Run("documents", "Read the statement and find the total value claimed."), Run("coverage", "Was the policy valid, and does it cover this loss?"), Run("compliance", "Does the claim follow the claims handling rules?")]);
        var documents = reports["documents"];
        var attachments = documents.GetProperty("facts").GetProperty("attachments").GetInt32();
        if (Text(documents, "verdict") != "Pass" && attachments > 0 && plans == 1)
            return ("", [("set_plan", new { tasks = Plan("Find the value in the attachments"), reason = "The statement gives no value, so the attachments have to be read" })]);
        if (plans == 2 && done.Count(d => d.Tool == "run_agent" && Text(d.Arguments, "taskId") == "documents") == 1) return ("", [Run("documents", "The statement gives no value. Read every attachment and add it up.")]);
        if (!reports.ContainsKey("risk")) return ("", [Run("risk", "Look at earlier claims on this policy and at the story.")]);

        var concerns = reports.Values.Where(r => Text(r, "verdict") != "Pass").Select(r => Text(r, "summary")).ToList();
        var claimed = documents.GetProperty("facts").TryGetProperty("claimedAmount", out var v) ? v.GetDecimal() : 0;
        var deductible = reports["coverage"].GetProperty("facts").GetProperty("deductible").GetDecimal();
        var payout = Math.Max(0, claimed - deductible);
        if (concerns.Count == 0) return ("", [("settle_claim", new { amount = payout, reason = $"${claimed} proven minus the ${deductible} deductible. All checks passed." })]);
        var covered = reports["coverage"].GetProperty("facts").GetProperty("covered").GetBoolean();
        return ("", [("escalate", new { recommendation = covered && payout > 0 ? "Approved" : "Declined", amount = covered ? payout : 0, reason = string.Join(" ", concerns) })]);
    }

    private static List<(string, object)> Examine(string agent, string claimId, string instruction, List<Done> done)
    {
        static List<(string, object)> Report(bool pass, string summary, object facts) => [("submit_report", new { verdict = pass ? "Pass" : "Concern", summary, facts })];
        JsonElement? Result(string tool) => done.LastOrDefault(d => d.Tool == tool)?.Result;

        if (Result("get_claim") is not { } claim) return [("get_claim", new { claimId })];
        var policyNumber = Text(claim, "policyNumber");
        var loss = DateOnly.Parse(Text(claim, "lossDate"), CultureInfo.InvariantCulture);
        switch (agent)
        {
            case Specialists.Document:
                var names = claim.GetProperty("attachments").EnumerateArray().Select(a => a.GetString()!).ToList();
                var read = done.Where(d => d.Tool == "get_claim_attachment").ToList();
                if (instruction.Contains("attachment", StringComparison.OrdinalIgnoreCase) && read.Count < names.Count) return [.. names.Select(name => ("get_claim_attachment", (object)new { claimId, name }))];
                var total = Total().Match(string.Join(" ", read.Select(r => Text(r.Result, "text")).Prepend(Text(claim, "statement"))));
                return total.Success
                    ? Report(true, $"The claimed value is ${total.Groups[1].Value}.", new { claimedAmount = decimal.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture), attachments = names.Count })
                    : Report(false, names.Count > 0 ? "The statement gives no value. It refers to attachments." : "The claim gives no value, and there are no attachments.", new { attachments = names.Count });
            case Specialists.Coverage:
                if (Result("get_policy") is not { } policy) return [("get_policy", new { policyNumber })];
                var valid = loss >= DateOnly.Parse(Text(policy, "validFrom"), CultureInfo.InvariantCulture) && loss <= DateOnly.Parse(Text(policy, "validTo"), CultureInfo.InvariantCulture);
                var type = policy.GetProperty("covers").EnumerateArray().Any(c => c.GetString() == Text(claim, "type"));
                return Report(valid && type, !valid ? $"The policy wasn't valid on the date of the loss. It ended on {Text(policy, "validTo")}." : type ? $"The policy was valid and covers {Text(claim, "type")}." : $"The policy doesn't cover {Text(claim, "type")}.",
                    new { covered = valid && type, deductible = policy.GetProperty("deductible"), maximumPayout = policy.GetProperty("maximumPayout") });
            case Specialists.Risk:
                if (Result("get_policy_history") is not { } history) return [("get_policy_history", new { policyNumber })];
                var recent = history.GetProperty("claimsInLast12Months").GetInt32();
                return Report(recent <= 1, recent <= 1 ? "Nothing unusual." : $"There were already {recent} claims on this policy in the last 12 months.", new { claimsInLast12Months = recent });
            default:
                if (Result("search_documents") is null) return [("search_documents", new { query = "claims reporting deadline", top = 2 })];
                var days = DateOnly.Parse(Text(claim, "reportedDate"), CultureInfo.InvariantCulture).DayNumber - loss.DayNumber;
                return Report(days <= 60, days <= 60 ? $"Reported after {days} days, within the 60-day deadline." : $"Reported after {days} days. The deadline is 60 days.", new { daysUntilReported = days });
        }
    }

    private static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "";
}
