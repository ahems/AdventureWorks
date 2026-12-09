using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Messaging.EventHubs;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

/// <summary>
/// Turns Azure SQL Change Event Streaming (CES) CloudEvents from the sql-changes Event Hub into
/// coalesced Web PubSub cache-invalidation signals. Row values never leave this function.
/// </summary>
public sealed class DatabaseChangeNotifications(WebPubSubService publisher, ILogger<DatabaseChangeNotifications> logger)
{
    private static readonly Dictionary<string, string[]> Groups = new(StringComparer.Ordinal)
    {
        ["Sales.ShoppingCartItem"] = ["orders"],
        ["Sales.SalesOrderDetail"] = ["orders"],
        ["Production.WorkOrder"] = ["manufacturing-ops"],
        ["Production.WorkOrderRouting"] = ["manufacturing-ops"],
        ["Production.ProductInventory"] = ["manufacturing-ops", "warehouse", "supply-chain"],
        ["Production.Location"] = ["manufacturing-ops", "warehouse"],
        ["Production.BillOfMaterials"] = ["manufacturing-ops"],
        ["Production.Product"] = ["manufacturing-ops", "warehouse", "supply-chain"],
        ["Production.ProductCostHistory"] = ["manufacturing-ops", "finance"],
        ["Production.ProductListPriceHistory"] = ["manufacturing-ops", "finance"],
        ["Production.ProductModel"] = ["manufacturing-ops"],
        ["Production.TransactionHistory"] = ["manufacturing-ops", "warehouse", "finance"],
        ["Production.TransactionHistoryArchive"] = ["manufacturing-ops", "warehouse", "finance"],
        ["Purchasing.Vendor"] = ["supply-chain", "warehouse"],
        ["Purchasing.ProductVendor"] = ["supply-chain", "manufacturing-ops"],
        ["Purchasing.PurchaseOrderHeader"] = ["supply-chain", "warehouse", "finance"],
        ["Purchasing.PurchaseOrderDetail"] = ["supply-chain", "warehouse"],
        ["Production.ProductReview"] = ["reviews"],
        ["Production.ProductReviewReply"] = ["reviews"],
        ["Sales.SpecialOffer"] = ["promotions"],
        ["Sales.CurrencyRate"] = ["finance"],
        ["Sales.SpecialOfferProduct"] = ["promotions"]
    };

    public static IReadOnlyCollection<string> StreamedTables => Groups.Keys;

    [Function("DatabaseChanges")]
    public async Task Run(
        [EventHubTrigger("%SQL_CHANGES_EVENT_HUB%", Connection = "EventHubConnection", ConsumerGroup = "%SQL_CHANGES_CONSUMER_GROUP%", IsBatched = true)]
        EventData[] events)
    {
        using var attempt = BackgroundWorkTelemetry.Begin("sql-notifications");
        attempt.Tag("causal.boundary", "sql-change-event-streaming");
        var changes = new List<SqlChangeEvent>(events.Length);
        foreach (var message in events)
        {
            BackgroundWorkTelemetry.RecordNotificationAge(message.EnqueuedTime.UtcDateTime);
            var change = SqlChangeEventParser.Parse(message.EventBody.ToString(), message.Properties);
            if (change is null) continue;
            if (!Groups.ContainsKey(change.Entity))
            {
                logger.LogWarning("Ignoring Change Event Streaming event for unmapped table {Entity}.", change.Entity);
                continue;
            }
            changes.Add(change);
        }
        BackgroundWorkTelemetry.RecordNotificationBatch(changes.Count);
        foreach (var entity in changes.GroupBy(change => change.Entity))
        {
            var payload = new
            {
                @event = "database-changed",
                entity = entity.Key,
                changeTypes = entity.Select(change => change.ChangeType).Distinct().ToArray()
            };
            foreach (var group in Groups[entity.Key])
                await publisher.SendCoalescedAsync(group, entity.Key, payload);
        }
        // This means coalescing accepted the call, not delivery to a browser.
        attempt.Tag("publish.stage", "coalescing-call");
        attempt.Complete();
    }
}

public sealed record SqlChangeEvent(string Entity, string ChangeType);

/// <summary>
/// Parses the CES CloudEvent envelope (type com.microsoft.SQL.CES.DML.V1). Only the table and
/// operation are read; later segments of split messages are ignored because the first segment
/// already identifies the change, and its truncated data falls back to a header scan.
/// </summary>
public static partial class SqlChangeEventParser
{
    public static SqlChangeEvent? Parse(string body, IDictionary<string, object>? properties = null)
    {
        string? operation = null, schema = null, table = null;
        long segment = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            operation = ReadString(root, "operation");
            if (root.TryGetProperty("segmentindex", out var index))
                segment = index.ValueKind == JsonValueKind.Number ? index.GetInt64() : long.TryParse(index.GetString(), out var parsed) ? parsed : 0;
            if (root.TryGetProperty("data", out var data))
                (schema, table) = ReadSource(data);
        }
        catch (JsonException)
        {
        }
        if (segment > 0) return null;
        operation ??= ReadProperty(properties, "operation");
        if (operation is null && OperationPattern().Match(body) is { Success: true } op) operation = op.Groups[1].Value;
        if (schema is null || table is null)
        {
            var match = SourcePattern().Match(body.Replace("\\\"", "\""));
            if (match.Success) (schema, table) = (match.Groups[1].Value, match.Groups[2].Value);
        }
        var changeType = operation?.ToUpperInvariant() switch
        {
            "INS" or "INSERT" => "Insert",
            "UPD" or "UPDATE" => "Update",
            "DEL" or "DELETE" => "Delete",
            _ => null
        };
        return changeType is null || string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(table)
            ? null
            : new SqlChangeEvent($"{schema}.{table}", changeType);
    }

    private static (string?, string?) ReadSource(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var nested = JsonDocument.Parse(data.GetString()!);
                return ReadSource(nested.RootElement);
            }
            catch (JsonException) { return (null, null); }
        }
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("eventsource", out var source) && source.ValueKind == JsonValueKind.Object)
            return (ReadString(source, "schema"), ReadString(source, "tbl"));
        return (null, null);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ReadProperty(IDictionary<string, object>? properties, string name)
    {
        if (properties is null) return null;
        foreach (var key in new[] { name, "ce_" + name, "cloudEvents:" + name })
            if (properties.TryGetValue(key, out var value) && value is not null)
                return value is byte[] bytes ? System.Text.Encoding.UTF8.GetString(bytes) : value.ToString();
        return null;
    }

    [GeneratedRegex("\"schema\"\\s*:\\s*\"([A-Za-z0-9_]+)\"\\s*,\\s*\"tbl\"\\s*:\\s*\"([A-Za-z0-9_]+)\"")]
    private static partial Regex SourcePattern();

    [GeneratedRegex("\"operation\"\\s*:\\s*\"([A-Za-z]+)\"")]
    private static partial Regex OperationPattern();
}
