using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace api_functions.Services;

public record ActivityToolCall(string Name, string? CallId, string? Status,
    JsonNode? Arguments, JsonNode? Result, string? OmissionReason);

public sealed class ActivityEvidence
{
    public string? ResponseId { get; set; }
    public string? Model { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? CachedTokens { get; set; }
    public int? ReasoningTokens { get; set; }
    public double? DurationMs { get; set; }
    public string? DecisionSummary { get; set; }
    public List<ActivityToolCall> ToolCalls { get; set; } = [];
    public JsonNode? Plan { get; set; }
    public List<ActivityLogEntry> Timeline { get; set; } = [];

    public static ActivityEvidence FromResponse(FoundryAgentResponse response) => new()
    {
        ResponseId = response.ResponseId,
        Model = response.ServedModel,
        InputTokens = response.InputTokens,
        OutputTokens = response.OutputTokens,
        CachedTokens = response.CachedTokens,
        ReasoningTokens = response.ReasoningTokens,
        ToolCalls = response.ToolCalls,
    };

    public static string SafeText(string text) => MonitoringContent.Redact(text, int.MaxValue);

    /// <summary>
    /// Maps an order-generation log line to its persisted history form, or null when
    /// the line identifies a customer. Contact/payment steps are kept without details.
    /// </summary>
    public static string? OrderTimelineMessage(string msg)
    {
        var trimmed = msg.TrimStart();
        if (trimmed.StartsWith("Phone saved", StringComparison.OrdinalIgnoreCase))
            return "  Phone number saved (details excluded from history)";
        if (trimmed.StartsWith("Credit card saved", StringComparison.OrdinalIgnoreCase))
            return "  Payment card saved (details excluded from history)";
        if (msg.Contains("customer", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("profile", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("persona", StringComparison.OrdinalIgnoreCase)
            || msg.StartsWith("AI reasoning:", StringComparison.Ordinal)
            || msg.StartsWith("Done!", StringComparison.Ordinal))
            return null;
        return SafeText(msg);
    }

    // Only catalog and inventory evidence is retained. Customer tools may return
    // addresses, generated passwords or payment data even in successful responses.
    private static readonly HashSet<string> SafeTools = new(StringComparer.Ordinal)
    {
        "search_products", "get_product_details", "get_categories_with_products",
        "get_active_promotions", "find_complementary_products", "check_inventory_availability",
    };
    private static readonly HashSet<string> SafeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "items", "value", "products", "categories", "promotions", "inventory", "content", "text", "type",
        "result", "response", "data", "structuredContent",
        "ProductID", "product_id", "productId", "Name", "productName", "product_name", "Description",
        "ListPrice", "StandardCost", "Color", "Size", "Weight", "Quantity", "quantityAvailable",
        "availableQuantity", "inventoryLevel", "LocationID", "SpecialOfferID", "DiscountPct",
        "StartDate", "EndDate", "MinQty", "MaxQty", "Category", "ProductCategoryID", "ProductSubcategoryID",
        "query", "searchTerm", "search_term", "categoryId", "subcategoryId", "limit", "count",
        "productIds", "product_ids", "inStock", "recentSalesCount", "currentPrice", "reason",
    };

    public static ActivityToolCall CaptureTool(JsonElement item)
    {
        string? Read(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var name = Read("name") ?? "unknown";
        var allowed = SafeTools.Contains(name);
        return new(name, Read("call_id") ?? Read("id"), Read("status"),
            allowed && item.TryGetProperty("arguments", out var arguments) ? Project(arguments) : null,
            allowed && item.TryGetProperty("output", out var output) ? Project(output, allowPlainText: true) : null,
            allowed ? "Only allowlisted catalog/inventory fields are retained; missing results were not supplied."
                : "Inputs/results omitted because this tool can return sensitive customer data.");
    }

    private static JsonNode? Project(JsonElement value, bool allowPlainText = false)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(value.GetString()!);
                return Project(parsed.RootElement, allowPlainText);
            }
            catch (JsonException)
            {
                var text = value.GetString()!;
                // Catalog tools intentionally return human-readable text. Customer
                // payloads and suspicious embedded sensitive fields are still excluded.
                return allowPlainText && !Regex.IsMatch(text,
                    @"(?i)customer\s+lives|password|addressline|phone|credit.?card|authorization|bearer")
                    ? JsonValue.Create(SafeText(text)) : null;
            }
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var result = new JsonObject();
            foreach (var property in value.EnumerateObject())
                if (SafeFields.Contains(property.Name))
                    result[property.Name] = property.Name is "text" or "result" or "response" or "data" or "structuredContent"
                        ? Project(property.Value, allowPlainText)
                        : property.Value.ValueKind == JsonValueKind.String
                        ? JsonValue.Create(SafeText(property.Value.GetString()!))
                        : Project(property.Value, allowPlainText);
            return result;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var result = new JsonArray();
            foreach (var element in value.EnumerateArray()) result.Add(Project(element, allowPlainText));
            return result;
        }
        return JsonNode.Parse(value.GetRawText());
    }
}

public record ActivityLogEntry(DateTimeOffset At, string Message, string Type);
