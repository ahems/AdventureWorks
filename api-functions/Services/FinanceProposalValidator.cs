using System.Text.Json;
using System.Text.RegularExpressions;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>A validated recommended action from the hosted finance agent, ready to become a proposal.</summary>
public sealed record FinanceRecommendation(
    string Kind,
    bool Executable,
    string Title,
    string? Rationale,
    string? ParametersJson,
    decimal? EstimatedImpactUsd,
    string? Handoff);

/// <summary>
/// Strictly validates hosted-agent <c>recommendedActions</c>. Only the four bounded finance actions
/// with complete, in-range parameters become executable proposals; anything else (unknown kinds,
/// missing/invalid/extra parameters, salary or supplier notes) becomes an advisory proposal that a
/// person can only acknowledge. Execution re-validates through <see cref="FinanceActionService"/>.
/// </summary>
public static class FinanceProposalValidator
{
    public const int MaxRecommendations = 10;
    public const int MaxTitleLength = 200;
    public const int MaxRationaleLength = 1000;
    public const decimal MaxImpactUsd = 1_000_000_000m;

    private static readonly Regex HandoffPattern = new(@"\A[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public static readonly IReadOnlySet<string> ExecutableKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        FinanceProposalEntity.ChangeListPrice,
        FinanceProposalEntity.DiscontinueProduct,
        FinanceProposalEntity.AdjustPromotion,
        FinanceProposalEntity.SetStoreCreditHold,
    };

    private static readonly Dictionary<string, HashSet<string>> AllowedParameters = new(StringComparer.Ordinal)
    {
        [FinanceProposalEntity.ChangeListPrice] = ["productId", "newListPrice", "reason"],
        [FinanceProposalEntity.DiscontinueProduct] = ["productId", "reason"],
        [FinanceProposalEntity.AdjustPromotion] = ["specialOfferId", "newDiscountPct", "endNow", "reason"],
        [FinanceProposalEntity.SetStoreCreditHold] = ["storeId", "creditHold", "reason"],
    };

    /// <summary>Validates every recommended action (capped at <see cref="MaxRecommendations"/>); items without a title are dropped.</summary>
    public static List<FinanceRecommendation> ParseRecommendations(JsonElement findings)
    {
        var result = new List<FinanceRecommendation>();
        if (findings.ValueKind != JsonValueKind.Object ||
            !findings.TryGetProperty("recommendedActions", out var items) || items.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in items.EnumerateArray())
        {
            if (result.Count == MaxRecommendations) break;
            if (Validate(item) is { } recommendation) result.Add(recommendation);
        }
        return result;
    }

    /// <summary>Validates one recommended action; returns null when it has no usable title.</summary>
    public static FinanceRecommendation? Validate(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var title = Text(item, "title", MaxTitleLength);
        if (title is null) return null;
        var rationale = Text(item, "rationale", MaxRationaleLength);
        var kind = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        decimal? impact = item.TryGetProperty("estimatedImpactUsd", out var i) && i.ValueKind == JsonValueKind.Number &&
            i.TryGetDecimal(out var value) && Math.Abs(value) <= MaxImpactUsd ? Math.Round(value, 2) : null;
        var handoffText = item.TryGetProperty("handoff", out var h) && h.ValueKind == JsonValueKind.String
            ? h.GetString()?.Trim().ToLowerInvariant() : null;
        var handoff = handoffText is not null && HandoffPattern.IsMatch(handoffText) ? handoffText : null;

        string? parametersJson = null;
        var executable = kind is not null && ExecutableKinds.Contains(kind) && handoff is null &&
            item.TryGetProperty("parameters", out var parameters) &&
            TryCanonicalParameters(kind, parameters, rationale ?? title, out parametersJson);
        return new FinanceRecommendation(
            executable ? kind! : FinanceProposalEntity.Advisory,
            executable, title, rationale, executable ? parametersJson : null, impact, handoff);
    }

    /// <summary>
    /// Validates executable parameters and returns them as canonical JSON. A missing reason falls back
    /// to the proposal rationale (the action service requires one).
    /// </summary>
    public static bool TryCanonicalParameters(string kind, JsonElement parameters, string fallbackReason, out string? json)
    {
        json = null;
        if (parameters.ValueKind != JsonValueKind.Object || !AllowedParameters.TryGetValue(kind, out var allowed))
            return false;
        foreach (var property in parameters.EnumerateObject())
            if (!allowed.Contains(property.Name)) return false;

        string reason;
        if (parameters.TryGetProperty("reason", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            if (r.ValueKind != JsonValueKind.String) return false;
            reason = ManufacturingActivityEvidence.CleanText(r.GetString() ?? string.Empty).Trim();
        }
        else reason = fallbackReason;
        if (reason.Length > FinanceActionService.MaxReasonLength) reason = reason[..FinanceActionService.MaxReasonLength];
        if (string.IsNullOrWhiteSpace(reason)) return false;

        try
        {
            switch (kind)
            {
                case FinanceProposalEntity.ChangeListPrice:
                {
                    if (!PositiveId(parameters, "productId", out var productId) ||
                        !parameters.TryGetProperty("newListPrice", out var p) || p.ValueKind != JsonValueKind.Number ||
                        !p.TryGetDecimal(out var price))
                        return false;
                    FinanceActionService.ValidateListPrice(0m, price);
                    json = JsonSerializer.Serialize(new ListPriceChangeRequest(productId, price, reason), JsonOpts);
                    return true;
                }
                case FinanceProposalEntity.DiscontinueProduct:
                {
                    if (!PositiveId(parameters, "productId", out var productId)) return false;
                    json = JsonSerializer.Serialize(new DiscontinueProductRequest(productId, reason), JsonOpts);
                    return true;
                }
                case FinanceProposalEntity.AdjustPromotion:
                {
                    if (!PositiveId(parameters, "specialOfferId", out var offerId)) return false;
                    decimal? pct = null;
                    if (parameters.TryGetProperty("newDiscountPct", out var d) && d.ValueKind != JsonValueKind.Null)
                    {
                        if (d.ValueKind != JsonValueKind.Number || !d.TryGetDecimal(out var parsed)) return false;
                        pct = parsed;
                    }
                    var endNow = false;
                    if (parameters.TryGetProperty("endNow", out var e) && e.ValueKind != JsonValueKind.Null)
                    {
                        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                        endNow = e.GetBoolean();
                    }
                    FinanceActionService.ValidateDiscount(pct, endNow);
                    json = JsonSerializer.Serialize(new PromotionAdjustRequest(offerId, pct, endNow, reason), JsonOpts);
                    return true;
                }
                case FinanceProposalEntity.SetStoreCreditHold:
                {
                    if (!PositiveId(parameters, "storeId", out var storeId) ||
                        !parameters.TryGetProperty("creditHold", out var c) ||
                        c.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return false;
                    json = JsonSerializer.Serialize(new StoreCreditHoldRequest(storeId, c.GetBoolean(), reason), JsonOpts);
                    return true;
                }
            }
        }
        catch (FinanceActionException)
        {
            return false;
        }
        return false;
    }

    /// <summary>Executes an approved executable proposal through the single finance action path.</summary>
    public static Task<FinanceActionResult> ExecuteAsync(
        FinanceActionService actions, FinanceProposalEntity proposal, string actor)
    {
        if (!proposal.Executable || string.IsNullOrEmpty(proposal.ParametersJson) ||
            !Guid.TryParse(proposal.ProposalId, out var proposalId))
            throw new FinanceActionException("Proposal is not executable.");
        return proposal.Kind switch
        {
            FinanceProposalEntity.ChangeListPrice => actions.ChangeListPriceAsync(
                Read<ListPriceChangeRequest>(proposal.ParametersJson), actor, proposalId),
            FinanceProposalEntity.DiscontinueProduct => actions.DiscontinueProductAsync(
                Read<DiscontinueProductRequest>(proposal.ParametersJson), actor, proposalId),
            FinanceProposalEntity.AdjustPromotion => actions.AdjustPromotionAsync(
                Read<PromotionAdjustRequest>(proposal.ParametersJson), actor, proposalId),
            FinanceProposalEntity.SetStoreCreditHold => actions.SetStoreCreditHoldAsync(
                Read<StoreCreditHoldRequest>(proposal.ParametersJson), actor, proposalId),
            _ => throw new FinanceActionException("Proposal is not executable."),
        };
    }

    private static T Read<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json, JsonOpts) ?? throw new FinanceActionException("Proposal parameters are invalid.");

    private static bool PositiveId(JsonElement parameters, string name, out int id)
    {
        id = 0;
        return parameters.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number &&
            e.TryGetInt32(out id) && id > 0;
    }

    private static string? Text(JsonElement item, string name, int max)
    {
        if (!item.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.String) return null;
        var text = ManufacturingActivityEvidence.CleanText(e.GetString() ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        return text.Length > max ? text[..max] : text;
    }

    /// <summary>Formats a USD amount for the hosted agent message (invariant culture).</summary>
    public static string Usd(decimal value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
}
