using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;

namespace api_functions.Services;

/// <summary>
/// Single-shot Azure AI Foundry Agent service that generates promotion suggestions by
/// reasoning over live inventory and sales data retrieved directly through SQL managed identity.
///
/// Foundry features used:
///   - structured_inputs    → promotion type, category, and date context resolved via Handlebars
///                            templates in the agent instructions; keeps the user message short
///   - x-memory-user-id     → scopes memory per promotion type so the agent recalls recent
///                            promotions and generates varied campaigns across successive runs
///   - previousResponseId   → enables admin refinement turns (e.g. 'increase discount to 20%')
///                            by continuing a stored Foundry conversation
///   - tool_choice: none → live product context is supplied by the server, not a remote MCP call
/// </summary>
public class PromotionAgentService
{
    private readonly ILogger<PromotionAgentService> _logger;
    private readonly TelemetryClient _telemetryClient;
    private readonly FoundryAgentClient _foundryClient;
    private readonly ProductService _productService;
    private readonly string _agentId;

    public PromotionAgentService(
        ILogger<PromotionAgentService> logger,
        IConfiguration configuration,
        FoundryAgentClient foundryClient,
        TelemetryClient telemetryClient,
        ProductService productService)
    {
        _logger = logger;
        _foundryClient = foundryClient;
        _telemetryClient = telemetryClient;
        _productService = productService;

        // PromotionAgentService relies on the structured_inputs and JSON output instructions
        // configured on admin-promotion-agent.
        var agentId = configuration["AI_AGENT_PROMOTION_ID"];
        _agentId = agentId ?? throw new InvalidOperationException(
            "AI_AGENT_PROMOTION_ID environment variable is not set");
    }

    /// <summary>
    /// Generate a promotion suggestion for the given parameters.
    /// Uses the same SQL query as the MCP GetProductsForPromotion tool to retrieve live data,
    /// then reasons about appropriate products, discount %, and campaign framing.
    /// Pass <paramref name="previousResponseId"/> to continue a refinement conversation
    /// (e.g. admin adjusts discount or target category in a follow-up turn).
    /// </summary>
    public async Task<PromotionSuggestionResult> GeneratePromotionAsync(
        string promotionType,
        string offerCategory,
        int? categoryId = null,
        string? categoryName = null,
        int? subcategoryId = null,
        string? subcategoryName = null,
        string? previousResponseId = null,
        string? conversationOwner = null)
    {
        using var operation = _telemetryClient.StartOperation<DependencyTelemetry>("PromotionAgent.Generate");
        operation.Telemetry.Properties["PromotionType"] = promotionType;
        operation.Telemetry.Properties["OfferCategory"] = offerCategory;
        operation.Telemetry.Properties["CategoryId"] = categoryId?.ToString() ?? "all";

        var startTime = DateTimeOffset.UtcNow;

        try
        {
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");

            // Build structured inputs to resolve Handlebars templates in the agent's Foundry
            // portal instructions. This replaces the inline categoryContext string-building and
            // the large interpolated userMessage that was here before.
            var structuredInputs = new Dictionary<string, object>
            {
                ["promotionType"]  = promotionType,
                ["offerCategory"]  = offerCategory,
                ["todayDate"]      = today
            };

            // Category/subcategory values are nullable; only add them when present so the
            // agent's {{#if categoryName}}...{{/if}} Handlebars blocks resolve correctly.
            if (!string.IsNullOrEmpty(categoryName))
                structuredInputs["categoryName"] = categoryName;
            if (!string.IsNullOrEmpty(subcategoryName))
                structuredInputs["subcategoryName"] = subcategoryName;
            if (categoryId.HasValue)
                structuredInputs["categoryId"] = categoryId.Value;
            if (subcategoryId.HasValue)
                structuredInputs["subcategoryId"] = subcategoryId.Value;

            // Scope Foundry memory per promotion type so the agent recalls what it recently
            // generated and produces more varied campaigns across successive admin runs.
            var memoryUserId = $"promotion-gen-{promotionType}";

            var productData = await _productService.GetProductsWithPromotionDataAsync(
                promotionType, categoryId, subcategoryId);
            var userMessage =
                "Generate a promotion campaign following the instructions. " +
                "The server has already retrieved the GetProductsForPromotion data below using " +
                "the requested category filters. Use only these products and figures; do not call " +
                "MCP tools or invent product IDs, prices, inventory or sales data.\n\n" + productData;

            // Invoke the Foundry agent via the Responses API (supports multi-turn refinement).
            // Passing previousResponseId continues a stored conversation so the admin can
            // refine the suggestion (e.g. 'increase discount to 25%') without losing context.
            var agentResponse = await _foundryClient.InvokeAsync(
                agentId: _agentId,
                userMessage: userMessage,
                userId: memoryUserId,
                previousResponseId: string.IsNullOrEmpty(previousResponseId) ? null : previousResponseId,
                structuredInputs: structuredInputs,
                toolChoice: "none",
                conversationOwner: conversationOwner,
                additionalInstructions:
                    "For this invocation, the server has already executed the promotion product query. " +
                    "Do not call GetProductsForPromotion or any other tool, regardless of earlier tool instructions. " +
                    "Use only the live product data in the current user message, including on refinement turns. " +
                    "Return ONLY a JSON object with description, discountPct (percentage), type, category, " +
                    "startDate, endDate, minQty, aiReasoning, and suggestedProducts. Each suggested product " +
                    "must have productId, productName, currentPrice, standardCost, inventoryLevel, " +
                    "recentSalesCount and reason. Never invent product IDs or financial figures.");
            var rawResponse = agentResponse.ResponseText;

            _logger.LogInformation("PromotionAgent raw response length: {Length}, tools used: {Tools}",
                rawResponse.Length, string.Join(",", agentResponse.ToolsUsed));

            var suggestion = ParsePromotionSuggestion(rawResponse);

            var requestedOfferCategory = NormalizeOfferCategory(offerCategory);
            if (!string.IsNullOrWhiteSpace(requestedOfferCategory)
                && !string.Equals(suggestion.Category, requestedOfferCategory, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "PromotionAgent returned mismatched category '{ActualCategory}' for requested '{RequestedCategory}'. Overriding suggestion category.",
                    suggestion.Category,
                    requestedOfferCategory);

                _telemetryClient.TrackEvent("PromotionAgent.CategoryCorrected", new Dictionary<string, string>
                {
                    ["RequestedCategory"] = requestedOfferCategory,
                    ["ModelCategory"] = suggestion.Category ?? string.Empty,
                    ["PromotionType"] = promotionType
                });

                suggestion.Category = requestedOfferCategory;
            }

            var schedule = PromotionSchedule.Normalize(suggestion.StartDate, suggestion.EndDate,
                DateOnly.FromDateTime(DateTime.UtcNow));
            if (schedule.Correction != null)
            {
                _logger.LogWarning("PromotionAgent schedule corrected: {Correction}", schedule.Correction);
                _telemetryClient.TrackEvent("PromotionAgent.ScheduleCorrected", new Dictionary<string, string>
                {
                    ["ModelStartDate"] = suggestion.StartDate,
                    ["ModelEndDate"] = suggestion.EndDate,
                    ["PromotionType"] = promotionType
                });
            }
            suggestion.StartDate = schedule.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            suggestion.EndDate = schedule.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            suggestion.ScheduleCorrection = schedule.Correction;

            var duration = DateTimeOffset.UtcNow - startTime;
            var evidence = ActivityEvidence.FromResponse(agentResponse);
            evidence.DurationMs = duration.TotalMilliseconds;
            evidence.DecisionSummary = ActivityEvidence.SafeText(suggestion.AiReasoning);
            evidence.Plan = JsonSerializer.SerializeToNode(new
            {
                productData = ActivityEvidence.SafeText(productData),
                toolPolicy = "Server retrieved live GetProductsForPromotion data; model tools disabled.",
                suggestion = JsonSerializer.Deserialize<JsonElement>(
                    ActivityEvidence.SafeText(JsonSerializer.Serialize(suggestion))),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            operation.Telemetry.Success = true;
            _telemetryClient.TrackEvent("PromotionAgent.Success", new Dictionary<string, string>
            {
                ["PromotionType"] = promotionType,
                ["ProductCount"] = suggestion.SuggestedProducts.Count.ToString(),
                ["DurationMs"] = duration.TotalMilliseconds.ToString("F0"),
                ["ThreadId"] = agentResponse.ResponseId ?? string.Empty
            });

            return new PromotionSuggestionResult
            {
                Suggestion = suggestion,
                ThreadId   = agentResponse.ResponseId,
                Evidence = evidence,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PromotionAgent failed for type={Type}", promotionType);
            operation.Telemetry.Success = false;
            _telemetryClient.TrackException(ex, new Dictionary<string, string>
            {
                ["Operation"] = "PromotionAgent.Generate",
                ["PromotionType"] = promotionType
            });
            throw;
        }
    }

    private static PromotionSuggestion ParsePromotionSuggestion(string rawResponse)
    {
        // Strip markdown code fences if present
        var cleaned = Regex.Replace(rawResponse, @"^```(?:json)?\s*", "", RegexOptions.Multiline);
        cleaned = Regex.Replace(cleaned, @"```\s*$", "", RegexOptions.Multiline).Trim();

        // Extract JSON object
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
            cleaned = cleaned.Substring(start, end - start + 1);

        return JsonSerializer.Deserialize<PromotionSuggestion>(cleaned,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("AI returned unparseable JSON");
    }

    private static string? NormalizeOfferCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return null;

        return category.Trim().ToLowerInvariant() switch
        {
            "customer" or "customers" => "Customer",
            "reseller" or "resellers" => "Reseller",
            "no discount" or "no-discount" or "nodiscount" => "No Discount",
            _ => null
        };
    }

    // The system prompt and tool configuration are managed in Azure AI Foundry on the agent definition.
}

/// <summary>Structured promotion suggestion returned by the AI agent.</summary>
public class PromotionSuggestion
{
    public string Description { get; set; } = string.Empty;
    public decimal DiscountPct { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public int MinQty { get; set; } = 1;
    public List<SuggestedProduct> SuggestedProducts { get; set; } = new();
    public string AiReasoning { get; set; } = string.Empty;

    /// <summary>Explains any server correction to the model's campaign dates; null when unchanged.</summary>
    public string? ScheduleCorrection { get; set; }
}

/// <summary>
/// Enforces the agent's campaign window (start within 2 weeks of today, end 1–8 weeks after
/// start) so model date mistakes, such as a wrong year across New Year, never reach SQL's
/// CK_SpecialOffer_EndDate constraint.
/// </summary>
public static class PromotionSchedule
{
    public const int MaxStartLeadDays = 14;
    public const int MinDurationDays = 1;
    public const int MaxDurationDays = 56;
    public const int DefaultDurationDays = 14;

    public record Result(DateOnly Start, DateOnly End, string? Correction);

    public static Result Normalize(string? startText, string? endText, DateOnly today)
    {
        var notes = new List<string>();

        var start = Fit(Parse(startText), d => d >= today && d <= today.AddDays(MaxStartLeadDays));
        if (start == null)
        {
            start = today;
            notes.Add($"start date '{startText}' was outside the next {MaxStartLeadDays} days, so the campaign starts today");
        }
        else if (start != Parse(startText))
            notes.Add($"start date '{startText}' had the wrong year and was corrected to {start:yyyy-MM-dd}");

        var s = start.Value;
        var parsedEnd = Parse(endText);
        var end = Fit(parsedEnd, d => d >= s.AddDays(MinDurationDays) && d <= s.AddDays(MaxDurationDays));
        if (end == null)
        {
            end = s.AddDays(DefaultDurationDays);
            notes.Add($"end date '{endText}' did not fall {MinDurationDays}–{MaxDurationDays} days after the start, so a {DefaultDurationDays}-day campaign was used");
        }
        else if (end != parsedEnd)
            notes.Add($"end date '{endText}' had the wrong year and was corrected to {end:yyyy-MM-dd}");

        return new(s, end.Value, notes.Count == 0 ? null : "Server corrected AI schedule: " + string.Join("; ", notes) + ".");
    }

    private static DateOnly? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (DateOnly.TryParseExact(trimmed.Length > 10 ? trimmed[..10] : trimmed, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;
        return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var any)
            ? DateOnly.FromDateTime(any) : null;
    }

    // Accepts the date as given, or the same month/day one year either side; models
    // commonly reuse the current year for dates that cross New Year.
    private static DateOnly? Fit(DateOnly? date, Func<DateOnly, bool> valid)
    {
        if (date is not { } d) return null;
        if (valid(d)) return d;
        foreach (var shifted in new[] { d.AddYears(1), d.AddYears(-1) })
            if (valid(shifted)) return shifted;
        return null;
    }
}

public class SuggestedProduct
{
    public int ProductId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public decimal StandardCost { get; set; }
    public int InventoryLevel { get; set; }
    public int RecentSalesCount { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Wraps a <see cref="PromotionSuggestion"/> with the Foundry response ID so callers
/// can chain refinement turns by passing ThreadId back as previousResponseId.
/// </summary>
public class PromotionSuggestionResult
{
    public ActivityEvidence Evidence { get; set; } = new();
    /// <summary>The AI-generated promotion suggestion.</summary>
    public PromotionSuggestion Suggestion { get; set; } = new();

    /// <summary>
    /// Foundry response ID. Pass back as previousResponseId in subsequent refinement
    /// requests to continue the stored conversation (multi-turn refinement).
    /// </summary>
    public string? ThreadId { get; set; }
}
