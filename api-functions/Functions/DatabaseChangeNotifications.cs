using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Messaging.EventHubs;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

/// <summary>
/// Turns Azure SQL Change Event Streaming (CES) CloudEvents from the sql-changes Event Hub into
/// coalesced Web PubSub cache-invalidation signals, and hands Sales.SalesOrderHeader inserts to
/// <see cref="OrderPlacedProcessor"/> for post-checkout processing. Row values never reach a browser.
/// </summary>
public sealed class DatabaseChangeNotifications(
    WebPubSubService publisher,
    OrderPlacedProcessor orders,
    IWorkOrderShortageCleanup shortages,
    ILogger<DatabaseChangeNotifications> logger,
    IFinanceAgentTrigger? financeTrigger = null,
    StaffingCoverageService? coverage = null,
    IPeopleAgentEnqueuer? peopleEnqueuer = null)
{
    public const string OrderHeaderTable = "Sales.SalesOrderHeader";
    public const string FinanceAccountTable = "Finance.Account";
    public const string WorkOrderRoutingTable = "Production.WorkOrderRouting";
    public static readonly TimeSpan CoverageCheckInterval = TimeSpan.FromMinutes(5);
    private static long _lastCoverageCheckTicks;

    private static readonly Dictionary<string, string[]> Groups = new(StringComparer.Ordinal)
    {
        ["Sales.SalesOrderHeader"] = ["orders"],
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
        ["Sales.SpecialOfferProduct"] = ["promotions"],
        ["Finance.Account"] = ["finance"],
        ["People.Timecard"] = ["people"],
        ["People.TimeOffRequest"] = ["people"],
        ["People.RosterAssignment"] = ["people"],
        ["HumanResources.EmployeeDepartmentHistory"] = ["people"],
        ["HumanResources.EmployeePayHistory"] = ["people"]
    };

    public static IReadOnlyCollection<string> StreamedTables => Groups.Keys;

    // A failed order step rethrows so the whole batch is retried; the order ledger makes the
    // retry resume each order where it stopped, and duplicate invalidations are harmless.
    [Function("DatabaseChanges")]
    [ExponentialBackoffRetry(5, "00:00:05", "00:02:00")]
    public async Task Run(
        [EventHubTrigger("%SQL_CHANGES_EVENT_HUB%", Connection = "EventHubConnection", ConsumerGroup = "%SQL_CHANGES_CONSUMER_GROUP%", IsBatched = true)]
        EventData[] events)
    {
        using var attempt = BackgroundWorkTelemetry.Begin("sql-notifications");
        attempt.Tag("causal.boundary", "sql-change-event-streaming");
        var changes = new List<SqlChangeEvent>(events.Length);
        var placedOrders = new List<OrderPlacedChange>();
        var deletedWorkOrders = new HashSet<int>();
        foreach (var message in events)
        {
            BackgroundWorkTelemetry.RecordNotificationAge(message.EnqueuedTime.UtcDateTime);
            var body = message.EventBody.ToString();
            var change = SqlChangeEventParser.Parse(body, message.Properties);
            if (change is null) continue;
            if (!Groups.ContainsKey(change.Entity))
            {
                logger.LogWarning("Ignoring Change Event Streaming event for unmapped table {Entity}.", change.Entity);
                continue;
            }
            changes.Add(change);
            if (change is { Entity: OrderHeaderTable, ChangeType: "Insert" })
            {
                if (SqlChangeEventParser.ParseOrderPlacement(body) is { } order) placedOrders.Add(order);
                else logger.LogError("Sales.SalesOrderHeader insert event has no SalesOrderID primary key; order not processed.");
            }
            if (change is { Entity: "Production.WorkOrder", ChangeType: "Delete" })
            {
                if (SqlChangeEventParser.ParseDeletedWorkOrderId(body) is { } workOrderId)
                    deletedWorkOrders.Add(workOrderId);
                else
                    logger.LogError("Production.WorkOrder delete event has no WorkOrderID primary key; stale shortages may remain.");
            }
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

        var failures = new List<Exception>();
        foreach (var workOrderId in deletedWorkOrders)
        {
            try
            {
                await shortages.RemoveShortagesForWorkOrderAsync(workOrderId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to remove shortage rows for deleted WorkOrderID={WorkOrderId}; the batch will be retried.",
                    workOrderId);
                failures.Add(ex);
            }
        }
        foreach (var order in placedOrders.GroupBy(o => o.SalesOrderId)
                     .Select(g => g.FirstOrDefault(o => o.CustomerId is not null && o.OnlineOrderFlag is not null) ?? g.First()))
        {
            try
            {
                await orders.ProcessAsync(order);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post-checkout processing failed for SalesOrderID={SalesOrderId}; the batch will be retried.",
                    order.SalesOrderId);
                failures.Add(ex);
            }
        }
        if (financeTrigger is not null && changes.Any(change => change.Entity == FinanceAccountTable))
        {
            // Advisory: a failed cash check must not retry the batch (orders and shortages are idempotent,
            // but a review is not); the next Finance.Account change re-evaluates.
            try
            {
                await financeTrigger.EvaluateAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Finance agent cash trigger evaluation failed; the next Finance.Account change re-evaluates.");
            }
        }
        if (coverage is not null && peopleEnqueuer is not null && changes.Any(change => change.Entity == WorkOrderRoutingTable)
            && TryClaimCoverageCheck(DateTime.UtcNow))
        {
            // Advisory staffing check: new operation demand may open roster gaps. Throttled per instance;
            // the enqueuer applies the HR assistant's per-location cool-down. Never retries the batch.
            try
            {
                await coverage.DetectAndEnqueueAsync(peopleEnqueuer);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Staffing coverage check after work-order routing changes failed; a later change re-checks.");
            }
        }
        attempt.Tag("orders.placed", placedOrders.Count);
        attempt.Tag("workorders.deleted", deletedWorkOrders.Count);
        if (failures.Count > 0)
        {
            attempt.SetOutcome("partial");
            throw new AggregateException("One or more placed orders could not be processed.", failures);
        }
        attempt.Complete();
    }

    internal static bool TryClaimCoverageCheck(DateTime nowUtc)
    {
        var last = Interlocked.Read(ref _lastCoverageCheckTicks);
        if (nowUtc.Ticks - last < CoverageCheckInterval.Ticks) return false;
        return Interlocked.CompareExchange(ref _lastCoverageCheckTicks, nowUtc.Ticks, last) == last;
    }
}

public sealed record SqlChangeEvent(string Entity, string ChangeType);

/// <summary>
/// Parses the CES CloudEvent envelope (type com.microsoft.SQL.CES.DML.V1). <see cref="Parse"/> reads
/// only the table and operation; the specialized parsers also read event keys and the fields their
/// downstream processing needs. The live service numbers the first segment as 1, while documented
/// examples also use 0. Both are accepted; later segments are ignored. Truncated first
/// segments fall back to a header scan.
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
        if (segment > 1) return null;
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

    /// <summary>
    /// Reads a Sales.SalesOrderHeader insert. SalesOrderID comes from <c>eventsource.pkkey</c> (or a
    /// header scan of a truncated segment); CustomerID and OnlineOrderFlag come from
    /// <c>eventrow.current</c> when present and are otherwise left null for a SQL lookup.
    /// </summary>
    public static OrderPlacedChange? ParseOrderPlacement(string body)
    {
        int? salesOrderId = null, customerId = null;
        bool? onlineOrderFlag = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("data", out var data))
            {
                using var nested = data.ValueKind == JsonValueKind.String ? JsonDocument.Parse(data.GetString()!) : null;
                var payload = nested?.RootElement ?? data;
                if (payload.ValueKind == JsonValueKind.Object)
                {
                    if (payload.TryGetProperty("eventsource", out var source) && source.ValueKind == JsonValueKind.Object &&
                        source.TryGetProperty("pkkey", out var keys) && keys.ValueKind == JsonValueKind.Array)
                        foreach (var key in keys.EnumerateArray())
                            if (string.Equals(ReadString(key, "columnname"), "SalesOrderID", StringComparison.OrdinalIgnoreCase))
                                salesOrderId = ReadInt(key, "value");
                    if (payload.TryGetProperty("eventrow", out var row) && row.ValueKind == JsonValueKind.Object &&
                        row.TryGetProperty("current", out var current))
                    {
                        using var currentDocument = current.ValueKind == JsonValueKind.String ? JsonDocument.Parse(current.GetString()!) : null;
                        var values = currentDocument?.RootElement ?? current;
                        salesOrderId ??= ReadInt(values, "SalesOrderID");
                        customerId = ReadInt(values, "CustomerID");
                        onlineOrderFlag = ReadBool(values, "OnlineOrderFlag");
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
        if (salesOrderId is null && OrderKeyPattern().Match(body.Replace("\\\"", "\"")) is { Success: true } match)
            salesOrderId = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return salesOrderId is > 0 ? new OrderPlacedChange(salesOrderId.Value, customerId, onlineOrderFlag) : null;
    }

    public static int? ParseDeletedWorkOrderId(string body)
    {
        int? workOrderId = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("data", out var data))
            {
                using var nested = data.ValueKind == JsonValueKind.String ? JsonDocument.Parse(data.GetString()!) : null;
                var payload = nested?.RootElement ?? data;
                if (payload.ValueKind == JsonValueKind.Object)
                {
                    if (payload.TryGetProperty("eventsource", out var source) && source.ValueKind == JsonValueKind.Object &&
                        source.TryGetProperty("pkkey", out var keys) && keys.ValueKind == JsonValueKind.Array)
                        foreach (var key in keys.EnumerateArray())
                            if (string.Equals(ReadString(key, "columnname"), "WorkOrderID", StringComparison.OrdinalIgnoreCase))
                                workOrderId = ReadInt(key, "value");

                    if (workOrderId is null && payload.TryGetProperty("eventrow", out var row) &&
                        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("old", out var old))
                    {
                        using var oldDocument = old.ValueKind == JsonValueKind.String
                            ? JsonDocument.Parse(old.GetString()!)
                            : null;
                        workOrderId = ReadInt(oldDocument?.RootElement ?? old, "WorkOrderID");
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        if (workOrderId is null && WorkOrderKeyPattern().Match(body.Replace("\\\"", "\"")) is { Success: true } match &&
            int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            workOrderId = parsed;
        return workOrderId is > 0 ? workOrderId : null;
    }

    private static int? ReadInt(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool? ReadBool(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.GetInt32() != 0,
            JsonValueKind.String => value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => null
            },
            _ => null
        };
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

    [GeneratedRegex("\"columnname\"\\s*:\\s*\"SalesOrderID\"\\s*,\\s*\"value\"\\s*:\\s*\"?([0-9]+)")]
    private static partial Regex OrderKeyPattern();

    [GeneratedRegex("\"columnname\"\\s*:\\s*\"WorkOrderID\"\\s*,\\s*\"value\"\\s*:\\s*\"?([0-9]+)")]
    private static partial Regex WorkOrderKeyPattern();

    [GeneratedRegex("\"operation\"\\s*:\\s*\"([A-Za-z]+)\"")]
    private static partial Regex OperationPattern();
}
