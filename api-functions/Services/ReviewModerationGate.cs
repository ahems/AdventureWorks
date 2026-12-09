using api_functions.Models;

namespace api_functions.Services;

/// <summary>Outcome of the review moderation Decisions gate.</summary>
/// <param name="Status">approved, held or rejected (see <see cref="ReviewModerationStatus"/>).</param>
/// <param name="Confidence">Gate confidence, or null when the gate was not used.</param>
/// <param name="Reason">Short machine-readable reason without review text.</param>
public sealed record ReviewModerationVerdict(string Status, double? Confidence, string Reason)
{
    public bool IsApproved => Status == ReviewModerationStatus.Approved;
}

/// <summary>
/// Pre-screens a pending review with the Azure OpenAI Decisions API before the review-analysis
/// agent drafts a public reply. Only a confident "approve" continues to the agent; a confident
/// "reject" hides the review, and anything else (low confidence, refusal or an unavailable gate)
/// fails closed to "held" for staff review. When Decisions is not configured every review is
/// approved for the existing agent path.
/// </summary>
public static class ReviewModerationGate
{
    public const string UseCase = "review_moderation";
    public const double Threshold = 0.8;

    public static readonly IReadOnlyList<DecisionChoice> Choices =
    [
        new("approve", "A genuine opinion about the product or the buying experience, positive or negative, that is safe to publish."),
        new("hold", "Unclear or borderline content that a person should check before it is published."),
        new("reject", "Spam, advertising, abuse, hate, harassment, content unrelated to the product, or personal data such as email addresses, phone numbers or street addresses.")
    ];

    private const string Instructions =
        "You moderate customer product reviews for the AdventureWorks cycling store before publication. " +
        "Negative reviews and criticism of the product or store are legitimate and must be approved when they are genuine. " +
        "Choose reject only for clear spam, abuse, unrelated content or personal data; choose hold when unsure.";

    public static async Task<ReviewModerationVerdict> EvaluateAsync(
        DecisionService decisions, ReviewModerationQueueMessage review, CancellationToken cancellationToken = default)
    {
        if (!decisions.IsEnabled)
            return new ReviewModerationVerdict(ReviewModerationStatus.Approved, null, "decision:disabled");

        var input =
            $"Product: {review.ProductName}\nRating: {review.Rating} of 5\nReviewer name: {review.ReviewerName}\nReview:\n{review.Comments}";
        var outcome = await decisions.ChooseAsync(UseCase, input, Instructions, Choices, Threshold, cancellationToken);
        double? confidence = outcome.Status is DecisionOutcome.Decided or DecisionOutcome.Abstained
            ? outcome.Confidence
            : null;

        if (outcome.IsConfident && outcome.Choice == "approve")
            return new ReviewModerationVerdict(ReviewModerationStatus.Approved, confidence, "decision:approve");
        if (outcome.IsConfident && outcome.Choice == "reject")
            return new ReviewModerationVerdict(ReviewModerationStatus.Rejected, confidence, "decision:reject");

        var reason = outcome.Status switch
        {
            DecisionOutcome.Decided => "decision:hold",
            DecisionOutcome.Abstained => "decision:low-confidence",
            DecisionOutcome.Refused => "decision:refused",
            _ => "decision:unavailable"
        };
        return new ReviewModerationVerdict(ReviewModerationStatus.Held, confidence, reason);
    }
}
