using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;

namespace api_functions.Services;

public record ActivityHistoryItem(string Id, DateTimeOffset At, string Status, string Title,
    string? Summary, double? DurationMs, bool HasDetails, string? Category)
{
    public ActivityUsage? Usage { get; init; }
    public ModelCostEstimate? EstimatedCost { get; init; }
}

/// <summary>Reported token usage kept on the compact index row so lists can show cost without reading details.</summary>
public record ActivityUsage(string? Model, int? InputTokens, int? OutputTokens, int? CachedTokens, int? ReasoningTokens)
{
    public static ActivityUsage? From(ActivityEvidence? evidence) =>
        evidence is null || evidence.InputTokens is null && evidence.OutputTokens is null ? null
            : new(evidence.Model, evidence.InputTokens, evidence.OutputTokens, evidence.CachedTokens, evidence.ReasoningTokens);

    public void WriteTo(TableEntity row)
    {
        row["Model"] = Model; row["InputTokens"] = InputTokens; row["OutputTokens"] = OutputTokens;
        row["CachedTokens"] = CachedTokens; row["ReasoningTokens"] = ReasoningTokens;
    }

    public static ActivityUsage? Read(TableEntity row) =>
        row.GetInt32("InputTokens") is null && row.GetInt32("OutputTokens") is null ? null
            : new(row.GetString("Model"), row.GetInt32("InputTokens"), row.GetInt32("OutputTokens"),
                row.GetInt32("CachedTokens"), row.GetInt32("ReasoningTokens"));
}
public record ActivityHistoryPage(IReadOnlyList<ActivityHistoryItem> Items, string? NextCursor);
public record ActivityHistorySummary(int RunCount, int PricedRunCount, decimal EstimatedUsd);

public class ActivityHistoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _uri;
    private readonly WebPubSubService _publisher;
    private readonly ModelPricingService _pricing;

    public ActivityHistoryService(IConfiguration configuration, WebPubSubService publisher, ModelPricingService pricing)
    {
        _pricing = pricing;
        _uri = configuration["AzureWebJobsStorage:tableServiceUri"]
            ?? $"https://{configuration["AzureWebJobsStorage:accountName"]
                ?? throw new InvalidOperationException("Storage account is not configured.")}.table.core.windows.net";
        _publisher = publisher;
    }

    private TableClient Table(string feature, bool notify = false)
    {
        var name = feature == "shopping" ? "shoppingSimulator" : "awAutoPromotionConfig";
        return notify ? new NotifyingTableClient(new Uri(_uri), name, new DefaultAzureCredential(),
            _publisher, feature == "shopping" ? "shopping-simulator" : "promotions")
            : new TableClient(new Uri(_uri), name, new DefaultAzureCredential());
    }

    public static string NewId() => $"{DateTimeOffset.MaxValue.Ticks - DateTimeOffset.UtcNow.Ticks:D19}-{Guid.NewGuid():N}";

    public static IReadOnlyList<string> SplitDetails(object details)
    {
        var json = JsonSerializer.Serialize(details, JsonOptions);
        // UTF-16 strings in Azure Tables have a 64 KiB property limit. Store
        // independent chunk rows so neither property nor entity limits clip evidence.
        var chunks = new List<string>();
        for (var offset = 0; offset < json.Length;)
        {
            var length = Math.Min(24_000, json.Length - offset);
            if (offset + length < json.Length && char.IsHighSurrogate(json[offset + length - 1])) length--;
            chunks.Add(json.Substring(offset, length));
            offset += length;
        }
        return chunks;
    }

    public async Task SaveDetailsAsync(string feature, string id, object details)
        => await SaveDetailsAsync(Table(feature), id, details);

    public static async Task SaveDetailsAsync(TableClient table, string id, object details)
    {
        var chunks = SplitDetails(details);
        for (var i = 0; i < chunks.Count; i++)
            await table.UpsertEntityAsync(new TableEntity("activity-details", $"{id}-{i:D6}")
            {
                ["Json"] = chunks[i],
            }, TableUpdateMode.Replace);
        await table.UpsertEntityAsync(new TableEntity("activity-manifests", id)
        {
            ["Chunks"] = chunks.Count,
        }, TableUpdateMode.Replace);
    }

    public static async Task<JsonElement?> GetDetailsAsync(TableClient table, string id)
    {
        var manifest = await table.GetEntityIfExistsAsync<TableEntity>("activity-manifests", id);
        if (!manifest.HasValue) return null;
        var count = manifest.Value!.GetInt32("Chunks")
            ?? throw new InvalidOperationException("Activity detail manifest has no chunk count.");
        if (count < 1) throw new InvalidOperationException("Activity detail manifest is empty.");
        var parts = new List<string>();
        for (var i = 0; i < count; i++)
            parts.Add((await table.GetEntityAsync<TableEntity>("activity-details", $"{id}-{i:D6}")).Value.GetString("Json")
                ?? throw new InvalidOperationException("Activity detail chunk is empty."));
        using var doc = JsonDocument.Parse(string.Concat(parts));
        return doc.RootElement.Clone();
    }

    public async Task SavePromotionAsync(ActivityHistoryItem item, object details)
    {
        await SaveDetailsAsync("promotions", item.Id, details);
        var row = new TableEntity("activities", item.Id)
        {
            ["At"] = item.At, ["Status"] = item.Status, ["Title"] = item.Title,
            ["Summary"] = item.Summary, ["DurationMs"] = item.DurationMs, ["Category"] = item.Category,
        };
        item.Usage?.WriteTo(row);
        await Table("promotions", notify: true).UpsertEntityAsync(row, TableUpdateMode.Replace);
    }

    private static string HistoryFilter(string feature, string? cursor, string? status, DateTimeOffset? from, DateTimeOffset? to)
    {
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {(feature == "shopping" ? "results" : "activities")}");
        if (!string.IsNullOrEmpty(cursor)) filter += " and " + TableClient.CreateQueryFilter($"RowKey gt {cursor}");
        if (status is "completed" or "failed")
            filter += feature == "shopping"
                ? " and " + TableClient.CreateQueryFilter($"Success eq {status == "completed"}")
                : " and " + TableClient.CreateQueryFilter($"Status eq {status}");
        if (from.HasValue) filter += " and " + (feature == "shopping"
            ? TableClient.CreateQueryFilter($"CompletedAt ge {from.Value}")
            : TableClient.CreateQueryFilter($"At ge {from.Value}"));
        if (to.HasValue) filter += " and " + (feature == "shopping"
            ? TableClient.CreateQueryFilter($"CompletedAt lt {to.Value}")
            : TableClient.CreateQueryFilter($"At lt {to.Value}"));
        return filter;
    }

    /// <summary>Totals list-price estimates for a range, reading only the compact usage columns.</summary>
    public async Task<ActivityHistorySummary> SummarizeAsync(string feature, string? status, DateTimeOffset? from)
        => await SummarizeAsync(Table(feature).QueryAsync<TableEntity>(HistoryFilter(feature, null, status, from, null),
            maxPerPage: 1000, select: ["Model", "InputTokens", "OutputTokens", "CachedTokens"]), _pricing);

    public static async Task<ActivityHistorySummary> SummarizeAsync(AsyncPageable<TableEntity> rows, ModelPricingService pricing)
    {
        var count = 0;
        var priced = 0;
        decimal total = 0;
        await foreach (var row in rows)
        {
            count++;
            if (ActivityUsage.Read(row) is { } usage
                && await pricing.EstimateAsync(usage.Model, usage.InputTokens, usage.OutputTokens, usage.CachedTokens) is { } cost)
            {
                total += cost.EstimatedUsd;
                priced++;
            }
        }
        return new(count, priced, total);
    }

    public async Task<ActivityHistoryPage> ListAsync(string feature, int limit, string? cursor,
        string? status, DateTimeOffset? from, DateTimeOffset? to)
    {
        var filter = HistoryFilter(feature, cursor, status, from, to);
        var items = new List<ActivityHistoryItem>();
        await foreach (var row in Table(feature).QueryAsync<TableEntity>(filter, maxPerPage: limit + 1))
        {
            items.Add(feature == "shopping"
                ? new(row.RowKey, row.GetDateTimeOffset("CompletedAt")!.Value,
                    row.GetBoolean("Success") == true ? "completed" : "failed",
                    row.GetBoolean("Success") == true ? $"Order #{row.GetInt32("SalesOrderId")}" : "Order generation failed",
                    row.GetString("AiReasoning") ?? row.GetString("FailureCode"),
                    row.GetDouble("DurationMs"), row.GetBoolean("HasDetails") == true, row.GetString("OrderType"))
                : new(row.RowKey, row.GetDateTimeOffset("At")!.Value, row.GetString("Status")!,
                    row.GetString("Title")!, row.GetString("Summary"), row.GetDouble("DurationMs"), true, row.GetString("Category")));
            items[^1] = items[^1] with { Usage = ActivityUsage.Read(row) };
            if (items.Count > limit) break;
        }
        var page = new List<ActivityHistoryItem>();
        foreach (var item in items.Take(limit))
            page.Add(item.Usage is { } usage
                ? item with { EstimatedCost = await _pricing.EstimateAsync(usage.Model, usage.InputTokens, usage.OutputTokens, usage.CachedTokens) }
                : item);
        return new(page, items.Count > limit ? items[limit - 1].Id : null);
    }

    /// <summary>Adds a read-time list-price estimate to recorded evidence, so older records are priced too.</summary>
    private async Task<JsonNode?> WithEstimatedCostAsync(JsonElement details)
    {
        var root = JsonNode.Parse(details.GetRawText());
        if (root?["evidence"] is not JsonObject evidence) return root;
        static long? Count(JsonObject node, string key) =>
            node[key] is JsonValue value && value.TryGetValue<long>(out var count) ? count : null;
        var estimate = await _pricing.EstimateAsync(evidence["model"]?.GetValue<string>(),
            Count(evidence, "inputTokens"), Count(evidence, "outputTokens"), Count(evidence, "cachedTokens"));
        if (estimate != null) evidence["estimatedCost"] = JsonSerializer.SerializeToNode(estimate, JsonOptions);
        return root;
    }

    public async Task<HttpResponseData> ReadAsync(HttpRequestData req, string feature)
    {
        var response = req.CreateResponse(HttpStatusCode.OK);
        var detailId = req.Query["detail"];
        if (!string.IsNullOrEmpty(detailId))
        {
            var details = await GetDetailsAsync(Table(feature), detailId);
            if (!details.HasValue)
            {
                response.StatusCode = HttpStatusCode.NotFound;
                await response.WriteAsJsonAsync(new { error = "Detailed evidence was not recorded for this activity." });
                return response;
            }
            await response.WriteAsJsonAsync(await WithEstimatedCostAsync(details.Value));
            return response;
        }
        DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, out var date) ? date.ToUniversalTime() : null;
        var from = ParseDate(req.Query["from"]);
        var to = ParseDate(req.Query["to"]);
        var status = req.Query["status"];
        if ((!string.IsNullOrEmpty(req.Query["from"]) && from is null)
            || (!string.IsNullOrEmpty(req.Query["to"]) && to is null)
            || (from.HasValue && to.HasValue && from >= to)
            || (!string.IsNullOrEmpty(status) && status is not ("completed" or "failed")))
        {
            response.StatusCode = HttpStatusCode.BadRequest;
            await response.WriteAsJsonAsync(new { error = "Invalid history date range or status." });
            return response;
        }
        if (string.Equals(req.Query["summary"], "true", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(req.Query["cursor"]) || to.HasValue)
            {
                response.StatusCode = HttpStatusCode.BadRequest;
                await response.WriteAsJsonAsync(new { error = "History summaries accept only status and from." });
                return response;
            }
            await response.WriteAsJsonAsync(await SummarizeAsync(feature, status, from));
            return response;
        }
        var limit = int.TryParse(req.Query["limit"], out var l) ? Math.Clamp(l, 1, 50) : 20;
        await response.WriteAsJsonAsync(await ListAsync(feature, limit, req.Query["cursor"], status, from, to));
        return response;
    }
}
