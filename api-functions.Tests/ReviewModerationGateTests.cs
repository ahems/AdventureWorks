using api_functions.Models;
using api_functions.Services;
using Xunit;

namespace api_functions.Tests;

public class ReviewModerationGateTests
{
    private static readonly ReviewModerationQueueMessage Review = new()
    {
        JobId = "job",
        ProductReviewId = 42,
        Rating = 2,
        ReviewerName = "Sam",
        ProductName = "Road-150",
        Comments = "The saddle was uncomfortable after an hour."
    };

    [Theory]
    [InlineData("decided", "approve", 0.93, "approved", "decision:approve")]
    [InlineData("decided", "reject", 0.97, "rejected", "decision:reject")]
    [InlineData("decided", "hold", 0.9, "held", "decision:hold")]
    [InlineData("abstained", "approve", 0.55, "held", "decision:low-confidence")]
    [InlineData("refused", null, 0, "held", "decision:refused")]
    [InlineData("failed", null, 0, "held", "decision:unavailable")]
    public async Task Only_confident_approval_reaches_the_reply_agent_and_uncertainty_fails_closed(
        string status, string? choice, double confidence, string expectedStatus, string expectedReason)
    {
        var decisions = new FakeDecisionService(new DecisionOutcome(ReviewModerationGate.UseCase, status, choice, confidence));

        var verdict = await ReviewModerationGate.EvaluateAsync(decisions, Review);

        Assert.Equal(expectedStatus, verdict.Status);
        Assert.Equal(expectedReason, verdict.Reason);
        Assert.Equal(expectedStatus == ReviewModerationStatus.Approved, verdict.IsApproved);
        Assert.Equal(status is "decided" or "abstained" ? confidence : null, verdict.Confidence);
        Assert.Equal(ReviewModerationGate.UseCase, decisions.UseCase);
        Assert.Equal(ReviewModerationGate.Threshold, decisions.Threshold);
        Assert.Contains("uncomfortable", decisions.Input);
        Assert.Equal(["approve", "hold", "reject"], decisions.ChoiceValues);
    }

    [Fact]
    public async Task Without_a_Decisions_deployment_the_existing_agent_path_is_unchanged()
    {
        var decisions = new FakeDecisionService(new DecisionOutcome(ReviewModerationGate.UseCase, DecisionOutcome.Disabled, null, 0));

        var verdict = await ReviewModerationGate.EvaluateAsync(decisions, Review);

        Assert.True(verdict.IsApproved);
        Assert.Null(verdict.Confidence);
        Assert.Equal(0, decisions.Calls);
    }

    private sealed class FakeDecisionService(DecisionOutcome outcome) : DecisionService
    {
        public int Calls { get; private set; }
        public string? UseCase { get; private set; }
        public string Input { get; private set; } = string.Empty;
        public double Threshold { get; private set; }
        public string[] ChoiceValues { get; private set; } = [];
        public override bool IsEnabled => outcome.Status != DecisionOutcome.Disabled;

        public override Task<DecisionOutcome> ChooseAsync(string useCase, string input, string instructions,
            IReadOnlyList<DecisionChoice> choices, double threshold, CancellationToken cancellationToken = default)
        {
            Calls++;
            UseCase = useCase;
            Input = input;
            Threshold = threshold;
            ChoiceValues = choices.Select(c => c.Value).ToArray();
            return Task.FromResult(outcome);
        }
    }
}
