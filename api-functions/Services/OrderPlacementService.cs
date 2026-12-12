using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Queues;
using api_functions.Functions;
using api_functions.Models;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>A newly inserted Sales.SalesOrderHeader row read from a Change Event Streaming event.</summary>
public sealed record OrderPlacedChange(int SalesOrderId, int? CustomerId = null, bool? OnlineOrderFlag = null);

/// <summary>
/// Per-order progress for post-checkout processing. Change Event Streaming delivery is
/// at-least-once, so each step is recorded once it succeeds and a redelivered or retried
/// event resumes from the first incomplete step instead of repeating side effects.
/// </summary>
public sealed class OrderPlacementRecord
{
    public int SalesOrderId { get; init; }
    public bool PushSent { get; set; }
    public bool ReceiptQueued { get; set; }
    public bool StatusQueued { get; set; }
    public string? AgentRunId { get; set; }
    public bool AgentHandled { get; set; }
    public bool PromotionCounted { get; set; }
    public bool Completed { get; set; }
    public string? ETag { get; set; }
}

public interface IOrderPlacementLedger
{
    /// <summary>Returns the existing progress record for an order, creating an empty one if needed.</summary>
    Task<OrderPlacementRecord> ClaimAsync(int salesOrderId, CancellationToken cancellationToken);

    /// <summary>Persists progress; throws when another delivery changed the record concurrently.</summary>
    Task SaveAsync(OrderPlacementRecord record, CancellationToken cancellationToken);
}

/// <summary>Azure Table Storage ledger (<c>awOrderPlacements</c>, provisioned by storage.bicep).</summary>
public sealed class TableOrderPlacementLedger(string tableServiceUri) : IOrderPlacementLedger
{
    public const string TableName = "awOrderPlacements";
    private const string PartitionKey = "order";
    private readonly TableClient _table = new(new Uri(tableServiceUri), TableName, new DefaultAzureCredential());

    public async Task<OrderPlacementRecord> ClaimAsync(int salesOrderId, CancellationToken cancellationToken)
    {
        var rowKey = RowKey(salesOrderId);
        try
        {
            var response = await _table.AddEntityAsync(new TableEntity(PartitionKey, rowKey), cancellationToken);
            return new OrderPlacementRecord { SalesOrderId = salesOrderId, ETag = response.Headers.ETag?.ToString() };
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            var entity = (await _table.GetEntityAsync<TableEntity>(PartitionKey, rowKey, cancellationToken: cancellationToken)).Value;
            return new OrderPlacementRecord
            {
                SalesOrderId = salesOrderId,
                PushSent = entity.GetBoolean(nameof(OrderPlacementRecord.PushSent)) ?? false,
                ReceiptQueued = entity.GetBoolean(nameof(OrderPlacementRecord.ReceiptQueued)) ?? false,
                StatusQueued = entity.GetBoolean(nameof(OrderPlacementRecord.StatusQueued)) ?? false,
                AgentRunId = entity.GetString(nameof(OrderPlacementRecord.AgentRunId)),
                AgentHandled = entity.GetBoolean(nameof(OrderPlacementRecord.AgentHandled)) ?? false,
                PromotionCounted = entity.GetBoolean(nameof(OrderPlacementRecord.PromotionCounted)) ?? false,
                Completed = entity.GetBoolean(nameof(OrderPlacementRecord.Completed)) ?? false,
                ETag = entity.ETag.ToString()
            };
        }
    }

    public async Task SaveAsync(OrderPlacementRecord record, CancellationToken cancellationToken)
    {
        var entity = new TableEntity(PartitionKey, RowKey(record.SalesOrderId))
        {
            [nameof(OrderPlacementRecord.PushSent)] = record.PushSent,
            [nameof(OrderPlacementRecord.ReceiptQueued)] = record.ReceiptQueued,
            [nameof(OrderPlacementRecord.StatusQueued)] = record.StatusQueued,
            [nameof(OrderPlacementRecord.AgentRunId)] = record.AgentRunId,
            [nameof(OrderPlacementRecord.AgentHandled)] = record.AgentHandled,
            [nameof(OrderPlacementRecord.PromotionCounted)] = record.PromotionCounted,
            [nameof(OrderPlacementRecord.Completed)] = record.Completed
        };
        var etag = record.ETag is null ? ETag.All : new ETag(record.ETag);
        var response = await _table.UpdateEntityAsync(entity, etag, TableUpdateMode.Replace, cancellationToken);
        record.ETag = response.Headers.ETag?.ToString();
    }

    private static string RowKey(int salesOrderId) => salesOrderId.ToString("D10");
}

/// <summary>
/// Server-side post-checkout processing for a new Sales.SalesOrderHeader row, driven by Azure SQL
/// Change Event Streaming. For each order it:
///   1. Publishes a sanitized <c>order-placed</c> signal to the <c>orders</c> Web PubSub group
///   2. Enqueues receipt generation + email on <c>order-receipt-generation</c>
///   3. Enqueues the order-status pipeline on <c>sales-order-status</c>
///   4. Unless the agent is Off, creates a pending run and enqueues <c>manufacturing-agent-queue</c>
///   5. Updates the auto-promotion counter and enqueues <c>auto-promotion-queue</c> at its threshold
/// Every step is recorded in <see cref="IOrderPlacementLedger"/> so redelivery never repeats it.
/// </summary>
public class OrderPlacedProcessor
{
    private const string ReceiptQueueName = "order-receipt-generation";
    private const string StatusQueueName = "sales-order-status";
    private const string AutoPromotionQueueName = "auto-promotion-queue";

    private readonly ILogger<OrderPlacedProcessor> _logger;
    private readonly IOrderPlacementLedger _ledger;
    private readonly OrderService _orderService;
    private readonly ManufacturingAgentConfigService _agentConfig;
    private readonly ManufacturingAgentRunService _runService;
    private readonly OrderPipelineConfigService _pipelineConfig;
    private readonly WebPubSubService _webPubSub;
    private readonly AutoPromotionConfigService _autoPromoConfig;

    public OrderPlacedProcessor(
        ILogger<OrderPlacedProcessor> logger,
        IOrderPlacementLedger ledger,
        OrderService orderService,
        ManufacturingAgentConfigService agentConfig,
        ManufacturingAgentRunService runService,
        OrderPipelineConfigService pipelineConfig,
        WebPubSubService webPubSub,
        AutoPromotionConfigService autoPromoConfig)
    {
        _logger = logger;
        _ledger = ledger;
        _orderService = orderService;
        _agentConfig = agentConfig;
        _runService = runService;
        _pipelineConfig = pipelineConfig;
        _webPubSub = webPubSub;
        _autoPromoConfig = autoPromoConfig;
    }

    public async Task ProcessAsync(OrderPlacedChange change, CancellationToken cancellationToken = default)
    {
        var salesOrderId = change.SalesOrderId;
        using var attempt = BackgroundWorkTelemetry.Begin("sql-order-placed",
            context: new QueueTelemetryContext(JobId: $"order-{salesOrderId}"));
        attempt.Tag("causal.boundary", "sql-change-event-streaming");
        attempt.Tag("order.id", salesOrderId);

        var record = await _ledger.ClaimAsync(salesOrderId, cancellationToken);
        if (record.Completed)
        {
            _logger.LogInformation("Order {SalesOrderId} was already processed; ignoring redelivered change event.", salesOrderId);
            attempt.SetOutcome("skipped");
            return;
        }

        if (!record.PushSent)
        {
            // Independent of the manufacturing agent mode; the orders group sanitizes the payload.
            await _webPubSub.SendToGroupAsync("orders", new { @event = "order-placed" });
            record.PushSent = true;
            await _ledger.SaveAsync(record, cancellationToken);
        }

        if (!record.ReceiptQueued)
        {
            await EnqueueReceiptAsync(salesOrderId);
            record.ReceiptQueued = true;
            await _ledger.SaveAsync(record, cancellationToken);
        }

        if (!record.StatusQueued)
        {
            await EnqueueStatusAsync(salesOrderId);
            record.StatusQueued = true;
            await _ledger.SaveAsync(record, cancellationToken);
        }

        int? customerId = null;
        bool? onlineOrderFlag = null;
        if (!record.AgentHandled || !record.PromotionCounted)
        {
            (customerId, onlineOrderFlag) = await ResolveOrderAsync(change);
            if (customerId is null || onlineOrderFlag is null)
            {
                _logger.LogWarning("Order {SalesOrderId} no longer exists; skipping agent and promotion steps.", salesOrderId);
                record.AgentHandled = record.PromotionCounted = true;
            }
        }

        if (!record.AgentHandled)
        {
            var mode = await GetAgentModeAsync();
            if (mode != ManufacturingAgentMode.Off)
            {
                // Persist the run id before queueing so a retry reuses the same run record.
                if (record.AgentRunId is null)
                {
                    record.AgentRunId = await CreateAgentRunAsync(salesOrderId, customerId!.Value, mode);
                    await _ledger.SaveAsync(record, cancellationToken);
                }
                await EnqueueAgentAsync(salesOrderId, customerId!.Value, record.AgentRunId);
                await _webPubSub.SendToGroupAsync("manufacturing-agent",
                    new { @event = "run-created", runId = record.AgentRunId, salesOrderId });
                _logger.LogInformation("Enqueued manufacturing agent job for SalesOrderID={SalesOrderId}, RunId={RunId}, Mode={Mode}",
                    salesOrderId, record.AgentRunId, mode);
            }
            record.AgentHandled = true;
            await _ledger.SaveAsync(record, cancellationToken);
        }

        if (!record.PromotionCounted)
        {
            // Mark counted even when the check fails, so a retry never double-counts an order.
            try { await CountAutoPromotionAsync(onlineOrderFlag!.Value); }
            catch (Exception ex) { _logger.LogWarning(ex, "[AutoPromotion] Failed to check/enqueue auto-promotion threshold."); }
            record.PromotionCounted = true;
        }

        record.Completed = true;
        await _ledger.SaveAsync(record, cancellationToken);
        attempt.Complete();
    }

    protected virtual async Task<(int? CustomerId, bool? OnlineOrderFlag)> ResolveOrderAsync(OrderPlacedChange change)
    {
        if (change.CustomerId is not null && change.OnlineOrderFlag is not null)
            return (change.CustomerId, change.OnlineOrderFlag);
        var info = await _orderService.GetOrderPlacementInfoAsync(change.SalesOrderId);
        return info is null ? (null, null) : (info.Value.CustomerId, info.Value.OnlineOrderFlag);
    }

    protected virtual async Task EnqueueReceiptAsync(int salesOrderId)
    {
        // If no email is found, the receipt PDF is still generated but no email is sent.
        var emailInfo = await _orderService.GetCustomerEmailInfoBySalesOrderIdAsync(salesOrderId);
        var receiptMessage = JsonSerializer.Serialize(new
        {
            SalesOrderNumber = $"SO{salesOrderId}",
            EmailMetadata = emailInfo.HasValue
                ? new
                {
                    CustomerId = emailInfo.Value.CustomerId,
                    EmailAddressId = emailInfo.Value.EmailAddressId,
                    SalesOrderId = salesOrderId
                }
                : (object?)null
        });
        await GetQueue(ReceiptQueueName).SendObservedMessageAsync(receiptMessage);
        _logger.LogInformation("Enqueued receipt generation for SalesOrderID={SalesOrderId} (emailInfo={HasEmail})",
            salesOrderId, emailInfo.HasValue);
    }

    protected virtual async Task EnqueueStatusAsync(int salesOrderId)
    {
        var statusMessage = JsonSerializer.Serialize(new { SalesOrderID = salesOrderId, Status = 1 });
        var cfg = await _pipelineConfig.GetConfigAsync();
        var minMin = (double)cfg.ProcessingToApprovedMinMinutes;
        var maxMin = (double)cfg.ProcessingToApprovedMaxMinutes;
        var visibilityMinutes = minMin + (maxMin - minMin) * Random.Shared.NextDouble();
        await GetQueue(StatusQueueName).SendObservedMessageAsync(
            statusMessage, visibilityTimeout: TimeSpan.FromMinutes(visibilityMinutes), timeToLive: null);
        _logger.LogInformation(
            "Enqueued order status pipeline for SalesOrderID={SalesOrderId}, visibility={Minutes:F1} min (config: {Min}-{Max} min)",
            salesOrderId, visibilityMinutes, minMin, maxMin);
    }

    protected virtual Task<ManufacturingAgentMode> GetAgentModeAsync() => _agentConfig.GetModeAsync();

    protected virtual Task<string> CreateAgentRunAsync(int salesOrderId, int customerId, ManufacturingAgentMode mode) =>
        _runService.CreateRunAsync(salesOrderId, customerId, mode);

    /// <summary>
    /// The queue trigger (<see cref="ManufacturingAgentQueueTrigger"/>) picks the message up and invokes
    /// the hosted agent, with exponential-backoff retries on rate-limit failures.
    /// </summary>
    protected virtual Task EnqueueAgentAsync(int salesOrderId, int customerId, string runId)
    {
        var payload = JsonSerializer.Serialize(
            new ManufacturingAgentQueueMessage(salesOrderId, customerId, runId, RetryCount: 0),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return GetQueue(ManufacturingAgentRunService.QueueName).SendObservedMessageAsync(payload);
    }

    protected virtual async Task CountAutoPromotionAsync(bool onlineOrderFlag)
    {
        var (triggered, orderType) = await _autoPromoConfig.IncrementCounterAndCheckThresholdAsync(onlineOrderFlag);
        if (!triggered) return;
        await EnqueueAutoPromotionAsync(GetQueue(AutoPromotionQueueName), orderType);
        _logger.LogInformation("[AutoPromotion] Threshold met for {OrderType} — enqueued generation job.", orderType);
    }

    /// <summary>
    /// Sends raw JSON: the queue client is configured with <see cref="QueueMessageEncoding.Base64"/>,
    /// which already applies the single Base64 layer the Functions queue trigger decodes.
    /// </summary>
    public static Task EnqueueAutoPromotionAsync(QueueClient queue, string orderType) =>
        queue.SendObservedMessageAsync(AutoPromotionQueueTrigger.SerializeMessage(orderType));

    internal static QueueClient GetQueue(string name)
    {
        var queueServiceUri = Environment.GetEnvironmentVariable("AzureWebJobsStorage__queueServiceUri");
        if (string.IsNullOrEmpty(queueServiceUri))
        {
            var accountName = Environment.GetEnvironmentVariable("AzureWebJobsStorage__accountName")
                ?? throw new InvalidOperationException("AzureWebJobsStorage__accountName not found");
            queueServiceUri = $"https://{accountName}.queue.core.windows.net";
        }
        return new QueueServiceClient(new Uri(queueServiceUri), new DefaultAzureCredential(),
            new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 }).GetQueueClient(name);
    }
}
