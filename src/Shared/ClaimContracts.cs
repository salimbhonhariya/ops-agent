using System.Text.Json.Serialization;

namespace OpsAgent.Shared;

[JsonConverter(typeof(JsonStringEnumConverter<ClaimStatus>))]
public enum ClaimStatus { New, Approved, Declined }

[JsonConverter(typeof(JsonStringEnumConverter<ClaimDecision>))]
public enum ClaimDecision { Approved, Declined }

public sealed record ClaimSummary(string ClaimId, string PolicyNumber, string Type, DateOnly LossDate, DateOnly ReportedDate, ClaimStatus Status, decimal? PaidAmount);

/// <summary>What may be paid without a person. The Web API enforces this, whatever an AI decides.</summary>
public sealed record ClaimLimits(decimal PerClaim, decimal PerDay, int MaxRecentClaims);

public sealed record ClaimList(IReadOnlyList<ClaimSummary> Claims, ClaimLimits Limits);

public sealed record ClaimSettlement(ClaimDecision Decision, decimal Amount, string Reason, string SettledBy, string? ApprovedBy, DateTimeOffset At);

public sealed record ClaimDetails(
    string ClaimId, string PolicyNumber, string Type, DateOnly LossDate, DateOnly ReportedDate, string Statement,
    IReadOnlyList<string> Attachments, ClaimStatus Status, ClaimSettlement? Settlement, IReadOnlyList<Source> Sources);

public sealed record ClaimAttachment(string ClaimId, string Name, string Text, IReadOnlyList<Source> Sources);

public sealed record Policy(
    string PolicyNumber, string Holder, string Product, DateOnly ValidFrom, DateOnly ValidTo, IReadOnlyList<string> Covers,
    decimal MaximumPayout, decimal Deductible, IReadOnlyList<Source> Sources);

public sealed record PastClaim(string ClaimId, string Type, DateOnly LossDate, decimal Amount);

public sealed record PolicyHistory(string PolicyNumber, int ClaimsInLast12Months, IReadOnlyList<PastClaim> Claims);

public sealed record SubmitClaimRequest(string PolicyNumber, string Type, DateOnly LossDate, string Statement);

public sealed record SettleClaimRequest(ClaimDecision Decision, decimal Amount, string Reason);
