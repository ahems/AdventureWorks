using api_functions.Models;

namespace api_functions.Services;

/// <summary>Decision triage of one manufacturing proposal in Guided mode.</summary>
/// <param name="Recommendation">execute, review or skip (see <see cref="ManufacturingProposalGate"/>).</param>
/// <param name="Confidence">Decision confidence, or null when the gate was not used.</param>
/// <param name="Reason">Short machine-readable reason.</param>
public sealed record ManufacturingProposalVerdict(string Recommendation, double? Confidence, string Reason)
{
    public bool AutoReject => Recommendation == ManufacturingProposalGate.Skip;
}

/// <summary>
/// Triages agent proposals with the Azure OpenAI Decisions API in Guided mode. A confident "skip"
/// auto-rejects the proposal; a confident "execute" marks it as recommended; anything else (low
/// confidence, refusal, an unavailable gate or Decisions not configured) leaves it for human review.
/// The gate never executes an action: approval remains a signed-in user's decision.
/// </summary>
public static class ManufacturingProposalGate
{
    public const string UseCase = "manufacturing_guided";
    public const double Threshold = 0.85;
    public const string Execute = "execute";
    public const string Review = "review";
    public const string Skip = "skip";

    public static readonly IReadOnlyList<DecisionChoice> Choices =
    [
        new(Execute, "The action is clearly justified by the order and inventory context and is proportionate in quantity."),
        new(Review, "The action may be reasonable but a planner should check it, for example because the quantity, vendor or need is uncertain."),
        new(Skip, "The action is unnecessary, duplicated, disproportionate or not supported by the rationale.")
    ];

    private const string Instructions =
        "You triage action proposals from the AdventureWorks manufacturing agent before a planner sees them. " +
        "A manufacturing proposal starts a production run; a supply proposal places a purchase order with a vendor. " +
        "Choose execute only when the rationale clearly supports the action and quantity; choose skip only when the action is clearly not needed; otherwise choose review.";

    public static async Task<ManufacturingProposalVerdict> EvaluateAsync(
        DecisionService decisions, ManufacturingProposalEntity proposal, string? findingsSummary,
        CancellationToken cancellationToken = default)
    {
        if (!decisions.IsEnabled)
            return new ManufacturingProposalVerdict(Review, null, "decision:disabled");

        var input =
            $"Proposal type: {proposal.Type}\nProductID: {proposal.ProductId}\nQuantity: {proposal.Qty}\n" +
            (string.IsNullOrEmpty(proposal.VendorId) ? "" : $"VendorID: {proposal.VendorId}\n") +
            $"SalesOrderID: {proposal.SalesOrderId}\nAgent rationale: {proposal.Rationale}\n" +
            $"Agent findings for this order:\n{findingsSummary}";
        var outcome = await decisions.ChooseAsync(UseCase, input, Instructions, Choices, Threshold, cancellationToken);
        double? confidence = outcome.Status is DecisionOutcome.Decided or DecisionOutcome.Abstained
            ? outcome.Confidence
            : null;

        if (outcome.IsConfident && outcome.Choice is Execute or Skip)
            return new ManufacturingProposalVerdict(outcome.Choice, confidence, $"decision:{outcome.Choice}");

        var reason = outcome.Status switch
        {
            DecisionOutcome.Decided => "decision:review",
            DecisionOutcome.Abstained => "decision:low-confidence",
            DecisionOutcome.Refused => "decision:refused",
            _ => "decision:unavailable"
        };
        return new ManufacturingProposalVerdict(Review, confidence, reason);
    }
}
