using api_functions.Models;
using api_functions.Services;
using Xunit;

namespace api_functions.Tests;

public class ManufacturingProposalGateTests
{
    private static readonly ManufacturingProposalEntity Proposal = new()
    {
        ProposalId = "p1",
        Type = "supply",
        ProductId = 707,
        Qty = 40,
        VendorId = "1492",
        Rationale = "Helmet stock covers only 3 days of demand.",
        SalesOrderId = 75001,
    };

    [Theory]
    [InlineData("decided", "execute", 0.91, "execute", "decision:execute", false)]
    [InlineData("decided", "skip", 0.96, "skip", "decision:skip", true)]
    [InlineData("decided", "review", 0.9, "review", "decision:review", false)]
    [InlineData("abstained", "skip", 0.6, "review", "decision:low-confidence", false)]
    [InlineData("refused", null, 0, "review", "decision:refused", false)]
    [InlineData("failed", null, 0, "review", "decision:unavailable", false)]
    public async Task Only_a_confident_skip_rejects_and_uncertainty_stays_with_a_planner(
        string status, string? choice, double confidence, string expected, string reason, bool autoReject)
    {
        var decisions = new FakeDecisionService(new DecisionOutcome(ManufacturingProposalGate.UseCase, status, choice, confidence));

        var verdict = await ManufacturingProposalGate.EvaluateAsync(decisions, Proposal, "Order needs 40 helmets.");

        Assert.Equal(expected, verdict.Recommendation);
        Assert.Equal(reason, verdict.Reason);
        Assert.Equal(autoReject, verdict.AutoReject);
        Assert.Equal(status is "decided" or "abstained" ? confidence : null, verdict.Confidence);
        Assert.Equal(ManufacturingProposalGate.Threshold, decisions.Threshold);
        Assert.Contains("VendorID: 1492", decisions.Input);
        Assert.Contains("Order needs 40 helmets.", decisions.Input);
        Assert.Equal(["execute", "review", "skip"], decisions.ChoiceValues);
    }

    [Fact]
    public async Task Without_a_Decisions_deployment_every_proposal_waits_for_review()
    {
        var decisions = new FakeDecisionService(new DecisionOutcome(ManufacturingProposalGate.UseCase, DecisionOutcome.Disabled, null, 0));

        var verdict = await ManufacturingProposalGate.EvaluateAsync(decisions, Proposal, null);

        Assert.Equal(ManufacturingProposalGate.Review, verdict.Recommendation);
        Assert.Equal("decision:disabled", verdict.Reason);
        Assert.False(verdict.AutoReject);
        Assert.Equal(0, decisions.Calls);
    }

    private sealed class FakeDecisionService(DecisionOutcome outcome) : DecisionService
    {
        public int Calls { get; private set; }
        public string Input { get; private set; } = string.Empty;
        public double Threshold { get; private set; }
        public string[] ChoiceValues { get; private set; } = [];
        public override bool IsEnabled => outcome.Status != DecisionOutcome.Disabled;

        public override Task<DecisionOutcome> ChooseAsync(string useCase, string input, string instructions,
            IReadOnlyList<DecisionChoice> choices, double threshold, CancellationToken cancellationToken = default)
        {
            Calls++;
            Input = input;
            Threshold = threshold;
            ChoiceValues = choices.Select(c => c.Value).ToArray();
            return Task.FromResult(outcome);
        }
    }
}
