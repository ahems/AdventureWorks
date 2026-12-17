using System.Text.Json;

namespace api_functions.Services;

/// <summary>
/// A supply bottleneck the manufacturing agent could not resolve with its tools and
/// escalates to a human planner (for example, no vendor or vendor limits below the shortfall).
/// </summary>
public sealed record ManufacturingAttentionItem(
    int? ProductId, int? ComponentId, int? Shortfall, string Reason, string? SuggestedAction)
{
    public const int MaxItems = 10;
    private const int MaxTextLength = 400;

    /// <summary>
    /// Reads the optional humanAttention array. Malformed entries are skipped rather than
    /// failing the run, because escalations are advisory and the findings are still valid.
    /// </summary>
    internal static List<ManufacturingAttentionItem>? Parse(JsonElement findings)
    {
        if (!findings.TryGetProperty("humanAttention", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;
        var result = new List<ManufacturingAttentionItem>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || result.Count == MaxItems) continue;
            var reason = Text(item, "reason");
            if (reason == null) continue;
            result.Add(new(Id(item, "productId"), Id(item, "componentId"), Id(item, "shortfall"),
                reason, Text(item, "suggestedAction")));
        }
        return result.Count > 0 ? result : null;
    }

    public static string? Serialize(IReadOnlyCollection<ManufacturingAttentionItem>? items) =>
        items is { Count: > 0 } ? JsonSerializer.Serialize(items, JsonOptions) : null;

    public static List<ManufacturingAttentionItem> Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<ManufacturingAttentionItem>>(json, JsonOptions) ?? []; }
        catch (JsonException) { return []; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static int? Id(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 0) return n;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(),
            System.Globalization.NumberStyles.AllowThousands, System.Globalization.CultureInfo.InvariantCulture,
            out var s) && s >= 0) return s;
        return null;
    }

    private static string? Text(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = ManufacturingActivityEvidence.CleanText(value.GetString()!).Trim();
        if (text.Length == 0) return null;
        return text.Length > MaxTextLength ? text[..MaxTextLength] + "…" : text;
    }
}
