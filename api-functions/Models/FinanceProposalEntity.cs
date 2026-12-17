using Azure;
using Azure.Data.Tables;

namespace api_functions.Models;

/// <summary>
/// An AI Finance Manager recommendation awaiting a person's decision.
/// Table awFinanceProposals, PartitionKey = "proposals", RowKey = inverted-ms prefix + ProposalId.
/// </summary>
public class FinanceProposalEntity : ITableEntity
{
    public const string ChangeListPrice = "change_product_list_price";
    public const string DiscontinueProduct = "discontinue_product";
    public const string AdjustPromotion = "adjust_promotion";
    public const string SetStoreCreditHold = "set_store_credit_hold";
    public const string Advisory = "advisory";

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public string PartitionKey { get; set; } = "proposals";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string ProposalId { get; set; } = string.Empty;
    public string? RunId { get; set; }

    /// <summary>change_product_list_price | discontinue_product | adjust_promotion | set_store_credit_hold | advisory</summary>
    public string Kind { get; set; } = Advisory;

    /// <summary>True when approving runs the action through FinanceActionService.</summary>
    public bool Executable { get; set; }

    public string Title { get; set; } = string.Empty;
    public string? Rationale { get; set; }

    /// <summary>Validated, canonical action parameters (camelCase JSON) for executable kinds.</summary>
    public string? ParametersJson { get; set; }

    /// <summary>Stored as double: Table Storage has no decimal type.</summary>
    public double? EstimatedImpactUsd { get; set; }

    /// <summary>Another agent or team that should own the item, e.g. "hr-agent".</summary>
    public string? Handoff { get; set; }

    /// <summary>The awAgentHandoffs row sent for this proposal (sent | completed | failed | duplicate).</summary>
    public string? HandoffId { get; set; }
    public string? HandoffTargetRunId { get; set; }
    public string? HandoffStatus { get; set; }

    /// <summary>pending | executed | failed | rejected | expired | acknowledged</summary>
    public string Status { get; set; } = "pending";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.Add(Lifetime);
    public DateTimeOffset? DecidedAt { get; set; }

    /// <summary>Approving/rejecting actor ("{Category}:{SubjectId}"), "decision" (Guided triage) or "expired".</summary>
    public string? DecidedBy { get; set; }

    /// <summary>Human-readable result of the decision: execution summary, failure or acknowledgement.</summary>
    public string? Outcome { get; set; }

    public string? DecisionRecommendation { get; set; }
    public double? DecisionConfidence { get; set; }
    public string? DecisionRationale { get; set; }

    public static string NewRowKey(string proposalId) =>
        $"{(long)(DateTimeOffset.MaxValue - DateTimeOffset.UtcNow).TotalMilliseconds:D20}-{proposalId}";
}
