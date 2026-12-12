using System.Text.Json;
using Azure;
using Microsoft.Azure.Functions.Worker;
using Microsoft.ApplicationInsights;
using Microsoft.Extensions.Logging;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// Processes auto-promotion queue messages. When order volume thresholds are met,
/// generates a promotion via the AI agent, creates it in SQL, assigns products,
/// and expires any active promotions containing out-of-stock products.
/// <para>
/// Model capacity: when Foundry still returns 429 (exhausted token/request quota), the first
/// throttled job opens a shared pause (<see cref="ModelCapacityBackoff"/>, honouring Retry-After)
/// in <c>awAutoPromotionConfig</c>. Every queued job defers until it ends instead of calling the
/// exhausted model; a job is dropped after <see cref="MaxThrottleAttempts"/> throttled attempts.
/// </para>
/// </summary>
public class AutoPromotionQueueTrigger
{
    private const string QueueName = "auto-promotion-queue";
    internal const int MaxThrottleAttempts = 12;
    private static readonly string[] ConsumerPromotionTypes = ["Promotional Discount", "Clearance"];

    private readonly ILogger<AutoPromotionQueueTrigger> _logger;
    private readonly PromotionAgentService _promotionAgent;
    private readonly SpecialOfferService _specialOfferService;
    private readonly AutoPromotionConfigService _configService;
    private readonly WebPubSubService _webPubSub;
    private readonly TelemetryClient _telemetry;
    private readonly ActivityHistoryService _history;

    public AutoPromotionQueueTrigger(
        ILogger<AutoPromotionQueueTrigger> logger,
        PromotionAgentService promotionAgent,
        SpecialOfferService specialOfferService,
        AutoPromotionConfigService configService,
        WebPubSubService webPubSub,
        TelemetryClient telemetry,
        ActivityHistoryService history)
    {
        _logger = logger;
        _promotionAgent = promotionAgent;
        _specialOfferService = specialOfferService;
        _configService = configService;
        _webPubSub = webPubSub;
        _telemetry = telemetry;
        _history = history;
    }

    [Function(nameof(AutoPromotion_QueueTrigger))]
    public async Task AutoPromotion_QueueTrigger(
        [QueueTrigger(QueueName, Connection = "AzureWebJobsStorage")] string queueMessage)
    {
        using var attempt = BackgroundWorkTelemetry.Begin("auto-promotion", queueMessage);
        _logger.LogInformation("[AutoPromotion] Processing queue message.");

        AutoPromotionMessage? msg;
        try
        {
            msg = DeserializeMessage(queueMessage);
        }
        catch (Exception ex)
        {
            attempt.SetOutcome("rejected");
            _logger.LogError(ex, "[AutoPromotion] Failed to deserialise message — dropping.");
            return;
        }

        if (msg == null || string.IsNullOrEmpty(msg.OrderType))
        {
            attempt.SetOutcome("rejected");
            _logger.LogWarning("[AutoPromotion] Null or invalid message — dropping.");
            return;
        }

        // Shared model-capacity pause: do not call the exhausted model while throttled.
        var backoff = _configService.GetModelBackoff();
        ModelCapacityBackoffState? backoffState = null;
        try
        {
            backoffState = await backoff.GetAsync();
            var paused = ModelCapacityBackoff.Remaining(backoffState, DateTimeOffset.UtcNow);
            if (paused > TimeSpan.Zero)
            {
                var delay = await RequeueAsync(msg, paused);
                _logger.LogInformation("[AutoPromotion] Model capacity pause active; deferred {OrderType} job {Delay}s.",
                    msg.OrderType, (int)delay.TotalSeconds);
                attempt.SetOutcome("retrying");
                return;
            }
        }
        catch (RequestFailedException ex)
        {
            // Admission is advisory; a storage hiccup must not stall the queue.
            _logger.LogWarning("[AutoPromotion] Model backoff state unavailable (HTTP {Status}); proceeding.", ex.Status);
        }

        // Determine promotion parameters based on order type
        string promotionType = "Volume Discount";
        string offerCategory = "Reseller";
        var activityId = ActivityHistoryService.NewId();
        var startedAt = DateTimeOffset.UtcNow;
        var timeline = new List<ActivityLogEntry>();
        PromotionSuggestionResult? generation = null;
        int? createdId = null;
        var expiredIds = new List<int>();
        try
        {
            if (msg.OrderType != "store")
            {
                // A throttled retry keeps its type so the consumer alternation is not flipped twice.
                promotionType = msg.PromotionType is { } carried && ConsumerPromotionTypes.Contains(carried)
                    ? carried
                    : await _configService.GetAndToggleConsumerPromotionTypeAsync();
                offerCategory = "Customer";
            }

            _logger.LogInformation(
                "[AutoPromotion] Generating {Type} promotion for {Category} (triggered by {OrderType} orders).",
                promotionType, offerCategory, msg.OrderType);
            timeline.Add(new(DateTimeOffset.UtcNow,
                $"Order threshold reached: {msg.OrderType}; generating {promotionType} for {offerCategory}.", "info"));

            // Call the AI agent with no category filter (all products)
            var result = await _promotionAgent.GeneratePromotionAsync(
                promotionType, offerCategory);
            generation = result;
            timeline.Add(new(DateTimeOffset.UtcNow, "AI campaign suggestion received.", "success"));

            var suggestion = result.Suggestion;
            if (suggestion.ScheduleCorrection != null)
                timeline.Add(new(DateTimeOffset.UtcNow, suggestion.ScheduleCorrection, "warning"));

            // Create the promotion in SQL; dates are already normalized to yyyy-MM-dd.
            var newId = await _specialOfferService.GetNextSpecialOfferIdAsync();
            var startDate = DateTime.ParseExact(suggestion.StartDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var endDate = DateTime.ParseExact(suggestion.EndDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

            await _specialOfferService.UpsertSpecialOfferAsync(
                newId, "en",
                suggestion.Description,
                (double)suggestion.DiscountPct / 100.0,
                suggestion.Type,
                suggestion.Category,
                startDate, endDate,
                suggestion.MinQty, null);
            createdId = newId;
            timeline.Add(new(DateTimeOffset.UtcNow, $"Created promotion #{newId}: {suggestion.DiscountPct}% discount.", "success"));

            // Assign suggested products
            var productIds = suggestion.SuggestedProducts.Select(p => p.ProductId).ToList();
            if (productIds.Count > 0)
                await _specialOfferService.AssignProductsAsync(newId, productIds);
            timeline.Add(new(DateTimeOffset.UtcNow, $"Assigned {productIds.Count} suggested products.", "success"));

            await _configService.IncrementTotalCreatedAsync();

            _telemetry.TrackEvent("AutoPromotion.Created", new Dictionary<string, string>
            {
                ["PromotionType"] = promotionType,
                ["OfferCategory"] = offerCategory,
                ["TriggerOrderType"] = msg.OrderType,
                ["SpecialOfferID"] = newId.ToString(),
                ["ProductCount"] = productIds.Count.ToString()
            });

            _logger.LogInformation(
                "[AutoPromotion] Created SpecialOfferID={Id} ({Type}, {Pct}% off, {Products} products).",
                newId, promotionType, suggestion.DiscountPct, productIds.Count);

            // Expire out-of-stock promotions
            expiredIds = await _specialOfferService.ExpireOutOfStockPromotionsAsync();
            if (expiredIds.Count > 0)
            {
                _logger.LogInformation("[AutoPromotion] Expired {Count} promotion(s) with out-of-stock products: {Ids}",
                    expiredIds.Count, string.Join(", ", expiredIds));
                _telemetry.TrackEvent("AutoPromotion.ExpiredOutOfStock", new Dictionary<string, string>
                {
                    ["Count"] = expiredIds.Count.ToString(),
                    ["Ids"] = string.Join(",", expiredIds)
                });
            }

            timeline.Add(new(DateTimeOffset.UtcNow, $"Expired {expiredIds.Count} out-of-stock promotions.", "success"));
            await SaveActivityAsync("completed", null);

            // Push real-time notification
            await _webPubSub.SendToGroupAsync("promotions", new
            {
                @event = "auto-promotion-created",
                specialOfferId = newId,
                promotionType,
                offerCategory,
                description = suggestion.Description,
                discountPct = suggestion.DiscountPct,
                productCount = productIds.Count,
                expiredPromotionIds = expiredIds
            });
            if (backoffState is { ConsecutiveThrottles: > 0 })
            {
                try { await backoff.RecordSuccessAsync(); }
                catch (RequestFailedException) { /* escalation resets on the next success */ }
            }
            attempt.Complete();
        }
        catch (FoundryCapacityException ex)
        {
            await SaveActivityAsync("failed", "Model capacity exhausted; shared backoff will defer this attempt.");
            attempt.SetOutcome(await HandleRateLimitAsync(msg with { PromotionType = promotionType }, backoff, ex.RetryAfterSeconds));
        }
        catch (Exception ex)
        {
            timeline.Add(new(DateTimeOffset.UtcNow, "Processing failed; queue runtime may retry this attempt.", "error"));
            await SaveActivityAsync("failed", ActivityEvidence.SafeText(ex.Message));
            _logger.LogError(ex, "[AutoPromotion] Failed to generate/create promotion for {OrderType}.", msg.OrderType);
            _telemetry.TrackException(ex, new Dictionary<string, string>
            {
                ["Operation"] = "AutoPromotion.Generate",
                ["OrderType"] = msg.OrderType
            });
            throw; // Let the queue retry
        }

        async Task SaveActivityAsync(string status, string? error)
        {
            try
            {
                var summary = generation?.Evidence.DecisionSummary ?? error;
                var completedAt = DateTimeOffset.UtcNow;
                await _history.SavePromotionAsync(new(activityId, startedAt, status,
                    createdId.HasValue ? $"Promotion #{createdId}" : $"Auto-promotion ({msg.OrderType})",
                    summary is { Length: > 1000 } ? summary[..1000] : summary,
                    (completedAt - startedAt).TotalMilliseconds, true, msg.OrderType)
                    { Usage = ActivityUsage.From(generation?.Evidence) }, new
                    {
                        startedAt, completedAt, status, error, triggerOrderType = msg.OrderType,
                        promotionType, offerCategory, specialOfferId = createdId,
                        expiredPromotionIds = expiredIds, timeline, evidence = generation?.Evidence,
                        retryNote = "Each queue attempt is recorded separately; failure may follow partial SQL changes.",
                    });
            }
            catch (Exception historyError)
            {
                // History failure must not cause a successful SQL mutation to be retried.
                _logger.LogError(historyError, "[AutoPromotion] Activity history could not be persisted.");
            }
        }
    }

    private async Task<string> HandleRateLimitAsync(AutoPromotionMessage msg, ModelCapacityBackoff backoff, int retryAfterSeconds)
    {
        var throttleCount = msg.ThrottleCount + 1;
        if (throttleCount > MaxThrottleAttempts)
        {
            // Best effort: the next order threshold enqueues a fresh job.
            _logger.LogError("[AutoPromotion] Dropping {OrderType} job: model capacity unavailable after {Max} rate-limited attempts.",
                msg.OrderType, MaxThrottleAttempts);
            _telemetry.TrackEvent("AutoPromotion.ModelCapacityExhausted", new Dictionary<string, string>
            {
                ["OrderType"] = msg.OrderType,
                ["ThrottleCount"] = MaxThrottleAttempts.ToString()
            });
            return "failed";
        }

        TimeSpan paused;
        try
        {
            var state = await backoff.RecordThrottleAsync(retryAfterSeconds);
            paused = ModelCapacityBackoff.Remaining(state, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is RequestFailedException or InvalidOperationException)
        {
            // Fall back to a per-job pause when the shared row cannot be written.
            paused = ModelCapacityBackoff.PauseFor(throttleCount, retryAfterSeconds);
        }
        if (paused <= TimeSpan.Zero)
            paused = ModelCapacityBackoff.MinPause;

        var delay = await RequeueAsync(msg with { ThrottleCount = throttleCount }, paused);
        _logger.LogWarning(
            "[AutoPromotion] Model rate limited for {OrderType} job (throttle {Attempt}/{Max}, RetryAfter={RetryAfter}s). " +
            "Shared backoff; re-enqueued in {Delay}s.",
            msg.OrderType, throttleCount, MaxThrottleAttempts, retryAfterSeconds, (int)delay.TotalSeconds);
        return "retrying";
    }

    /// <summary>Re-enqueues after the pause plus jitter so deferred jobs do not resume together.</summary>
    private static async Task<TimeSpan> RequeueAsync(AutoPromotionMessage msg, TimeSpan paused)
    {
        var delay = paused + TimeSpan.FromSeconds(Random.Shared.Next(1, (int)Math.Clamp(paused.TotalSeconds, 2, 60)));
        await OrderPlacedProcessor.GetQueue(QueueName).SendObservedMessageAsync(
            JsonSerializer.Serialize(msg), visibilityTimeout: delay);
        return delay;
    }

    public record AutoPromotionMessage(
        string OrderType,
        QueueTelemetryContext? Telemetry = null,
        int ThrottleCount = 0,
        string? PromotionType = null);

    private static readonly JsonSerializerOptions MessageJsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string SerializeMessage(string orderType) =>
        JsonSerializer.Serialize(new AutoPromotionMessage(orderType));

    public static AutoPromotionMessage? DeserializeMessage(string queueMessage) =>
        JsonSerializer.Deserialize<AutoPromotionMessage>(queueMessage, MessageJsonOptions);
}
