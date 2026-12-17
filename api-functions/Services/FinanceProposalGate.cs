using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Triages AI Finance Manager proposals with the Decisions API in Guided mode. Mirrors
/// <see cref="ManufacturingProposalGate"/>: a confident "skip" auto-rejects the proposal, a confident
/// "execute" marks it as recommended and anything else waits for a person. The gate never executes.
/// Verdicts reuse <see cref="ManufacturingProposalVerdict"/> (the shared execute/review/skip triage result).
/// </summary>
public static class FinanceProposalGate
{
    public const string UseCase = "finance_guided";
    public const double Threshold = ManufacturingProposalGate.Threshold;
    public const string Execute = ManufacturingProposalGate.Execute;
    public const string Review = ManufacturingProposalGate.Review;
    public const string Skip = ManufacturingProposalGate.Skip;

    public static readonly IReadOnlyList<DecisionChoice> Choices =
    [
        new(Execute, "The action is clearly justified by the cash position and finance evidence and is proportionate."),
        new(Review, "The action may be reasonable but a finance manager should check it, for example because the impact, price or customer effect is uncertain."),
        new(Skip, "The action is unnecessary, duplicated, disproportionate or not supported by the rationale.")
    ];

    private const string Instructions =
        "You triage action proposals from the AdventureWorks AI Finance Manager before a finance manager sees them. " +
        "Proposals change a product list price, discontinue a product, adjust or end a promotion, set a store credit hold, " +
        "or are advisory notes that cannot be executed. Choose execute only when the rationale clearly supports the action; " +
        "choose skip only when the action is clearly not needed; otherwise choose review.";

    public static async Task<ManufacturingProposalVerdict> EvaluateAsync(
        DecisionService decisions, FinanceProposalEntity proposal, string? findingsSummary,
        CancellationToken cancellationToken = default)
    {
        if (!decisions.IsEnabled)
            return new ManufacturingProposalVerdict(Review, null, "decision:disabled");

        var input =
            $"Proposal kind: {proposal.Kind}\nExecutable: {proposal.Executable}\nTitle: {proposal.Title}\n" +
            (string.IsNullOrEmpty(proposal.ParametersJson) ? "" : $"Parameters: {proposal.ParametersJson}\n") +
            (proposal.EstimatedImpactUsd is { } impact
                ? $"Estimated impact USD: {impact.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}\n" : "") +
            (string.IsNullOrEmpty(proposal.Handoff) ? "" : $"Handoff: {proposal.Handoff}\n") +
            $"Agent rationale: {proposal.Rationale}\nAgent findings for this review:\n{findingsSummary}";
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
