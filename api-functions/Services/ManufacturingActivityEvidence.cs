using System.Text.Json;
using System.Text.RegularExpressions;

namespace api_functions.Services;

/// <summary>Projects public operational evidence, never the raw Responses envelope or reasoning.</summary>
public static class ManufacturingActivityEvidence
{
    private static readonly HashSet<string> SafeResponseTools = new(StringComparer.Ordinal)
    {
        "get_product_details", "check_inventory_availability", "get_production_feasibility",
        "get_all_products_feasibility", "get_manufacturing_catalog_snapshot", "get_overstock_items",
        "get_thin_margin_products", "get_component_shortage_forecast", "get_reorder_recommendations",
        "get_supply_quote", "get_supply_catalog", "get_supply_chain_vendors",
        "get_manufacturing_status", "get_active_manufacturing_operations",
        "begin_manufacturing_run", "place_supply_order",
    };
    private static readonly HashSet<string> SafeFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "productId", "orderId", "salesOrderId", "workOrderId", "purchaseOrderId", "vendorId", "locationId",
        "quantity", "qty", "orderQty", "stock", "stockAvailable", "availableQuantity", "safetyStockLevel",
        "reorderPoint", "minOrderQty", "maxOrderQty", "unitPrice", "totalCost", "leadTimeDays",
        "dueDate", "expectedDeliveryDate", "confirmed", "canManufacture", "feasible", "status",
        "products", "items", "value", "components", "inventory", "vendors", "workOrders", "shortages",
        "rootWorkOrderId", "workOrdersCreated", "leafWorkOrdersQueued", "unitCost", "required", "available",
    };

    public static string CleanText(string text)
    {
        text = ActivityEvidence.SafeText(text);
        text = Regex.Replace(text, @"(?i)\bBearer\s+\S+|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", "[redacted]");
        text = Regex.Replace(text, @"(?i)\b(?:password|secret|access[_-]?token|refresh[_-]?token|authorization|api[_-]?key|connection[_-]?string)\s*[:=]\s*[^\r\n,;]+", "[redacted]");
        text = Regex.Replace(text, @"[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}", "[redacted email]");
        text = Regex.Replace(text, @"(?<!\d)(?:\+?\d[\d ()-]{8,}\d)(?!\d)",
            match => match.Value.Count(char.IsDigit) >= 10 ? "[redacted phone]" : match.Value);
        text = Regex.Replace(text, @"(?im)\b(?:customer(?:\s*name)?|first\s*name|last\s*name|address|credit\s*card)\s*[:=]\s*[^\r\n;]+", "[redacted personal data]");
        return text;
    }

    public static (string Evidence, string Metrics) Extract(JsonElement root) =>
        Extract(root, SafeResponseTools, SafeFields);

    /// <summary>
    /// Projects evidence for another hosted agent: <paramref name="tools"/> may keep wrapped operational
    /// prose and <paramref name="fields"/> are the structured result fields that are kept.
    /// </summary>
    public static (string Evidence, string Metrics) Extract(
        JsonElement root, IReadOnlySet<string> tools, IReadOnlySet<string> fields)
    {
        if (root.ValueKind != JsonValueKind.Object) return ("[]", "{}");
        var evidence = new List<Dictionary<string, object?>>();
        // The hosted agent re-exposes each MCP call as a function_call plus a separate
        // function_call_output; pair them by call ID so each tool shows inputs and result.
        var calls = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var type) ||
                    type.ValueKind != JsonValueKind.String ||
                    type.GetString() is not ("mcp_call" or "function_call" or "function_call_output")) continue;
                var callId = SafeIdentifier(item, "call_id");
                if (type.GetString() == "function_call_output" && callId != null &&
                    calls.TryGetValue(callId, out var call))
                {
                    call["result"] = ProjectPayload(item, "output", fields,
                        tools.Contains(call["name"] as string ?? ""));
                    continue;
                }
                var name = SafeIdentifier(item, "name");
                var entry = new Dictionary<string, object?>
                {
                    ["type"] = type.GetString() == "function_call" ? "mcp_call" : type.GetString(),
                    ["name"] = name,
                    ["callId"] = callId,
                    ["status"] = SafeIdentifier(item, "status"),
                    ["inputs"] = ProjectPayload(item, "arguments", fields),
                    ["result"] = ProjectPayload(item, "output", fields, tools.Contains(name ?? "")),
                };
                evidence.Add(entry);
                if (callId != null) calls[callId] = entry;
            }
        }
        var metrics = new Dictionary<string, object>();
        var model = SafeIdentifier(root, "model");
        if (model != null) metrics["model"] = model;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "input_tokens", "output_tokens", "total_tokens" })
                if (usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0)
                    metrics[key] = count;
            foreach (var group in new[] { "input_tokens_details", "output_tokens_details" })
                if (usage.TryGetProperty(group, out var details) && details.ValueKind == JsonValueKind.Object)
                    foreach (var key in new[] { "cached_tokens", "reasoning_tokens" })
                        if (details.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0)
                            metrics[key] = count; // Counts only; never reasoning text.
        }
        return (JsonSerializer.Serialize(evidence), JsonSerializer.Serialize(metrics));
    }

    private static string? SafeIdentifier(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
        Regex.IsMatch(field.GetString()!, @"\A[A-Za-z0-9_.:/-]{1,160}\z")
            ? field.GetString() : null;

    private static object? ProjectPayload(JsonElement item, string key, IReadOnlySet<string> fields, bool allowResponseText = false)
    {
        if (!item.TryGetProperty(key, out var payload)) return null;
        if (payload.ValueKind != JsonValueKind.String) return Project(payload, 0, fields, allowResponseText);
        try
        {
            using var doc = JsonDocument.Parse(payload.GetString()!);
            return Project(doc.RootElement, 0, fields, allowResponseText);
        }
        catch (JsonException) { return ProjectOperationalText(payload.GetString()!); }
    }

    private static object? Project(JsonElement value, int depth, IReadOnlySet<string> fields, bool allowResponseText = false)
    {
        if (depth > 16) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Object => ProjectObject(value, depth, fields, allowResponseText),
            JsonValueKind.Array => value.EnumerateArray().Select(v => Project(v, depth + 1, fields, allowResponseText)).ToArray(),
            JsonValueKind.Number => value.Clone(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => SafeScalar(value.GetString()!),
            _ => null,
        };
    }

    private static string? SafeScalar(string value) =>
        Regex.IsMatch(value, @"\A(?:\d+(?:\.\d+)?|\d{4}-\d{2}-\d{2}(?:T[\d:.+-]+Z?)?|[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12})\z") ||
        new[] { "pending", "running", "completed", "failed", "approved", "rejected", "cancelled", "shipped",
            "delivered", "in process", "backordered", "available", "unavailable", "started", "stopped" }
            .Contains(value, StringComparer.OrdinalIgnoreCase) ? value : null;

    private static Dictionary<string, object?> ProjectObject(JsonElement value, int depth, IReadOnlySet<string> fields, bool allowResponseText)
    {
        var result = value.EnumerateObject().Where(p => fields.Contains(p.Name))
            .GroupBy(p => p.Name).Select(group => group.Last())
            .ToDictionary(p => p.Name, p => Project(p.Value, depth + 1, fields, allowResponseText));
        if (value.TryGetProperty("response", out var response))
            result["response"] = ProjectResponse(response, depth + 1, fields, allowResponseText);
        // MCP text-content wrappers contain human-readable tool results. Preserve
        // only recognized numeric operational labels, never the entire text body.
        if (value.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            result["operationalFields"] = ProjectOperationalText(text.GetString()!);
        if (value.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            result["content"] = Project(content, depth + 1, fields, allowResponseText);
        return result;
    }

    private static object? ProjectResponse(JsonElement response, int depth, IReadOnlySet<string> fields, bool allowText)
    {
        if (depth > 16) return null;
        if (response.ValueKind != JsonValueKind.String) return Project(response, depth, fields, allowText);
        var text = response.GetString()!;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return Project(doc.RootElement, depth, fields, allowText);
        }
        catch (JsonException)
        {
            // Only known non-customer tools can retain wrapped operational prose.
            // Suspicious results fall back to the existing numeric-only projection.
            return allowText && !Regex.IsMatch(text,
                @"(?i)\bcustomer\b|address|phone|password|passwd|credit.?card|authorization|bearer|access[_ -]?token|refresh[_ -]?token|connection[_ -]?string|chain.of.thought|reasoning")
                ? CleanText(text) : ProjectOperationalText(text);
        }
    }

    private static object? ProjectOperationalText(string text)
    {
        var fields = new Dictionary<string, decimal>();
        foreach (var label in new[] { "Root Work Order ID", "Total Work Orders Created", "Leaf Work Orders Queued",
            "Order ID", "Requested qty", "Min order qty", "Max order qty", "Qty", "Stock available",
            "Unit price", "Total cost", "Lead time", "Quantity", "Available quantity", "Safety stock level", "Reorder point" })
        {
            var match = Regex.Match(text, @"(?im)^\s*" + Regex.Escape(label) + @":\s*\$?([0-9]+(?:,[0-9]{3})*(?:\.[0-9]+)?)(?:\s*(?:days|units))?\s*$");
            if (match.Success && decimal.TryParse(match.Groups[1].Value,
                System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number))
                fields[label] = number;
        }
        return fields.Count > 0 ? fields : null;
    }
}
