using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpsAgent.Shared;

namespace OpsAgent.McpServer;

[McpServerToolType, Authorize(Policy = "read")]
public sealed class ClaimReadTools(KnowledgeApi api)
{
    [McpServerTool(Name = "list_claims", Title = "List claims", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists insurance claims with their status, and the limits for paying a claim without a person.")]
    public Task<ClaimList> List(CancellationToken ct) => api.GetAsync<ClaimList>("api/claims", ct);

    [McpServerTool(Name = "get_claim", Title = "Read a claim", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns one insurance claim: the customer's statement, policy number, dates, status and the names of attachments.")]
    public Task<ClaimDetails> Get([Description("Claim ID, such as CLM-1001")] string claimId, CancellationToken ct) =>
        api.GetAsync<ClaimDetails>($"api/claims/{Uri.EscapeDataString(claimId)}", ct);

    [McpServerTool(Name = "get_claim_attachment", Title = "Read a claim's attachment", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns the text of one attachment of a claim, such as a receipt.")]
    public Task<ClaimAttachment> Attachment([Description("Claim ID, such as CLM-1001")] string claimId, [Description("Attachment name from get_claim")] string name, CancellationToken ct) =>
        api.GetAsync<ClaimAttachment>($"api/claims/{Uri.EscapeDataString(claimId)}/attachments/{Uri.EscapeDataString(name)}", ct);

    [McpServerTool(Name = "get_policy", Title = "Read a policy", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns an insurance policy: validity, what it covers, maximum payout and deductible.")]
    public Task<Policy> Policy([Description("Policy number, such as P-100")] string policyNumber, CancellationToken ct) =>
        api.GetAsync<Policy>($"api/policies/{Uri.EscapeDataString(policyNumber)}", ct);

    [McpServerTool(Name = "get_policy_history", Title = "Read a policy's claim history", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Returns earlier claims on a policy and how many there were in the last 12 months.")]
    public Task<PolicyHistory> History([Description("Policy number, such as P-100")] string policyNumber, CancellationToken ct) =>
        api.GetAsync<PolicyHistory>($"api/policies/{Uri.EscapeDataString(policyNumber)}/claims", ct);
}

[McpServerToolType, Authorize(Policy = "act")]
public sealed class ClaimActionTools(KnowledgeApi api, ActorResolver actors)
{
    [McpServerTool(Name = "submit_claim", Title = "Submit a claim", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Submits a new insurance claim for a customer. A person must approve it first.")]
    public Task<ClaimDetails> Submit(
        RequestContext<CallToolRequestParams> context,
        [Description("Policy number, such as P-100")] string policyNumber,
        [Description("Type of loss, such as LostLuggage, Theft, WaterDamage or Collision")] string type,
        [Description("Date of the loss, as yyyy-MM-dd")] DateOnly lossDate,
        [Description("What happened and what it's worth, in the customer's words")] string statement,
        CancellationToken ct = default) =>
        api.ActAsync<ClaimDetails>(HttpMethod.Post, "api/claims", new SubmitClaimRequest(policyNumber, type, lossDate, statement), actors.Resolve(context), ct);

    [McpServerTool(Name = "settle_claim", Title = "Settle a claim", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Approves a claim and pays it, or declines it. Can't be undone. Without a person's approval, only small and clear claims within the automatic limits are accepted.")]
    public Task<ClaimDetails> Settle(
        RequestContext<CallToolRequestParams> context,
        [Description("Claim ID, such as CLM-1001")] string claimId,
        [Description("Approved or Declined")] ClaimDecision decision,
        [Description("Amount to pay, after the deductible. 0 when declining")] decimal amount,
        [Description("Why, in one or two sentences")] string reason,
        CancellationToken ct = default) =>
        // The one action that may arrive without an approval. The Web API then applies its limits.
        api.ActAsync<ClaimDetails>(HttpMethod.Post, $"api/claims/{Uri.EscapeDataString(claimId)}/settlement", new SettleClaimRequest(decision, amount, reason), actors.Resolve(context, approvalOptional: true), ct);
}
