using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using api_functions.Functions;
using api_functions.Models;
using api_functions.Services;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctions.Tests;

/// <summary>In-memory ledger that persists copies, like a table round-trip.</summary>
internal sealed class InMemoryOrderPlacementLedger : IOrderPlacementLedger
{
    private readonly Dictionary<int, OrderPlacementRecord> _records = [];

    public Task<OrderPlacementRecord> ClaimAsync(int salesOrderId, CancellationToken cancellationToken)
    {
        lock (_records)
        {
            if (!_records.ContainsKey(salesOrderId))
                _records[salesOrderId] = new OrderPlacementRecord { SalesOrderId = salesOrderId };
            return Task.FromResult(Copy(_records[salesOrderId]));
        }
    }

    public Task SaveAsync(OrderPlacementRecord record, CancellationToken cancellationToken)
    {
        lock (_records) _records[record.SalesOrderId] = Copy(record);
        return Task.CompletedTask;
    }

    public OrderPlacementRecord Get(int salesOrderId) { lock (_records) return Copy(_records[salesOrderId]); }

    private static OrderPlacementRecord Copy(OrderPlacementRecord r) => new()
    {
        SalesOrderId = r.SalesOrderId, PushSent = r.PushSent, ReceiptQueued = r.ReceiptQueued,
        StatusQueued = r.StatusQueued, AgentRunId = r.AgentRunId, AgentHandled = r.AgentHandled,
        PromotionCounted = r.PromotionCounted, Completed = r.Completed
    };
}

/// <summary>Processor whose external side effects are recorded instead of sent to Azure.</summary>
internal sealed class RecordingOrderProcessor(WebPubSubService publisher, IOrderPlacementLedger? ledger = null)
    : OrderPlacedProcessor(
        NullLogger<OrderPlacedProcessor>.Instance,
        ledger ?? new InMemoryOrderPlacementLedger(),
        new OrderService("Server=unit.invalid;Database=unit"),
        new ManufacturingAgentConfigService(NullLogger<ManufacturingAgentConfigService>.Instance, publisher),
        new ManufacturingAgentRunService(NullLogger<ManufacturingAgentRunService>.Instance,
            "https://unit.table.core.windows.net", "https://unit.queue.core.windows.net", publisher),
        new OrderPipelineConfigService(NullLogger<OrderPipelineConfigService>.Instance, publisher),
        publisher,
        new AutoPromotionConfigService(NullLogger<AutoPromotionConfigService>.Instance, publisher))
{
    public List<string> Calls { get; } = [];
    public ManufacturingAgentMode Mode { get; set; } = ManufacturingAgentMode.FullyAutonomous;
    public int StatusFailuresRemaining { get; set; }
    public (int? CustomerId, bool? OnlineOrderFlag)? StoredOrder { get; set; } = (29825, true);

    private void Record(string call) { lock (Calls) Calls.Add(call); }

    protected override Task<(int? CustomerId, bool? OnlineOrderFlag)> ResolveOrderAsync(OrderPlacedChange change)
    {
        if (change.CustomerId is not null && change.OnlineOrderFlag is not null)
            return Task.FromResult<(int?, bool?)>((change.CustomerId, change.OnlineOrderFlag));
        Record($"lookup:{change.SalesOrderId}");
        return Task.FromResult(StoredOrder ?? (null, null));
    }

    protected override Task EnqueueReceiptAsync(int salesOrderId) { Record($"receipt:{salesOrderId}"); return Task.CompletedTask; }

    protected override Task EnqueueStatusAsync(int salesOrderId)
    {
        if (StatusFailuresRemaining-- > 0) throw new InvalidOperationException("queue unavailable");
        Record($"status:{salesOrderId}");
        return Task.CompletedTask;
    }

    protected override Task<ManufacturingAgentMode> GetAgentModeAsync() => Task.FromResult(Mode);

    protected override Task<string> CreateAgentRunAsync(int salesOrderId, int customerId, ManufacturingAgentMode mode)
    {
        Record($"run:{salesOrderId}:{customerId}");
        return Task.FromResult($"run-{salesOrderId}");
    }

    protected override Task EnqueueAgentAsync(int salesOrderId, int customerId, string runId)
    {
        Record($"agent:{salesOrderId}:{runId}");
        return Task.CompletedTask;
    }

    protected override Task CountAutoPromotionAsync(bool onlineOrderFlag)
    {
        Record($"promotion:{onlineOrderFlag}");
        return Task.CompletedTask;
    }
}

public class OrderPlacedProcessorTests
{
    private sealed class NoOpShortageCleanup : IWorkOrderShortageCleanup
    {
        public Task<int> RemoveShortagesForWorkOrderAsync(int workOrderId) => Task.FromResult(0);
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("unit-test-token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class CapturingQueue : HttpMessageHandler
    {
        public List<string> MessageTexts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            MessageTexts.Add(XDocument.Parse(body).Descendants("MessageText").Single().Value);
            const string date = "Mon, 01 Jan 2024 00:00:00 GMT";
            return new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent(
                    $"<?xml version=\"1.0\" encoding=\"utf-8\"?><QueueMessagesList><QueueMessage><MessageId>id</MessageId>" +
                    $"<InsertionTime>{date}</InsertionTime><ExpirationTime>{date}</ExpirationTime>" +
                    $"<PopReceipt>pop</PopReceipt><TimeNextVisible>{date}</TimeNextVisible></QueueMessage></QueueMessagesList>",
                    Encoding.UTF8, "application/xml"),
            };
        }
    }

    private sealed class Publisher() : WebPubSubService(null, new DefaultAzureCredential(), NullLogger<WebPubSubService>.Instance)
    {
        public List<(string Group, JsonElement Payload)> Events { get; } = [];
        public override Task SendToGroupAsync(string group, object payload)
        {
            lock (Events) Events.Add((group,
                JsonSerializer.SerializeToElement(WebPubSubService.SanitizePayloadForGroup(group, payload))));
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("consumer")]
    [InlineData("store")]
    public async Task Auto_promotion_message_is_encoded_once_and_deserializes_in_the_queue_trigger(string orderType)
    {
        var transport = new CapturingQueue();
        var options = new QueueClientOptions
        {
            MessageEncoding = QueueMessageEncoding.Base64,
            Transport = new HttpClientTransport(new HttpClient(transport)),
        };
        options.Retry.MaxRetries = 0;
        var queue = new QueueClient(new Uri("https://unit.queue.core.windows.net/auto-promotion-queue"), new Credential(), options);

        await OrderPlacedProcessor.EnqueueAutoPromotionAsync(queue, orderType);

        // The Functions queue trigger removes exactly one Base64 layer before binding the string.
        var triggerInput = Encoding.UTF8.GetString(Convert.FromBase64String(Assert.Single(transport.MessageTexts)));
        var message = AutoPromotionQueueTrigger.DeserializeMessage(triggerInput);
        Assert.Equal(orderType, message?.OrderType);
    }

    [Fact]
    public async Task Redelivered_order_events_run_each_post_checkout_step_once()
    {
        var publisher = new Publisher();
        var processor = new RecordingOrderProcessor(publisher);
        var change = new OrderPlacedChange(43659, 29825, OnlineOrderFlag: true);

        await processor.ProcessAsync(change);
        await processor.ProcessAsync(change);

        Assert.Equal(new[] { "receipt:43659", "status:43659", "run:43659:29825", "agent:43659:run-43659", "promotion:True" },
            processor.Calls);
        Assert.Equal("{\"event\":\"orders-changed\"}", Assert.Single(publisher.Events, e => e.Group == "orders").Payload.GetRawText());
        var runCreated = Assert.Single(publisher.Events, e => e.Group == "manufacturing-agent").Payload;
        Assert.Equal("run-created", runCreated.GetProperty("event").GetString());
        Assert.Equal("run-43659", runCreated.GetProperty("runId").GetString());
    }

    [Fact]
    public async Task Failed_steps_resume_without_repeating_completed_side_effects()
    {
        var publisher = new Publisher();
        var ledger = new InMemoryOrderPlacementLedger();
        var processor = new RecordingOrderProcessor(publisher, ledger) { StatusFailuresRemaining = 1 };
        var change = new OrderPlacedChange(43660, 11000, OnlineOrderFlag: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(change));
        Assert.True(ledger.Get(43660).ReceiptQueued);
        Assert.False(ledger.Get(43660).Completed);

        await processor.ProcessAsync(change);

        Assert.Equal(new[] { "receipt:43660", "status:43660", "run:43660:11000", "agent:43660:run-43660", "promotion:False" },
            processor.Calls);
        Assert.Single(publisher.Events, e => e.Group == "orders");
        Assert.True(ledger.Get(43660).Completed);
    }

    [Fact]
    public async Task Agent_off_skips_the_run_and_missing_row_values_are_looked_up()
    {
        var publisher = new Publisher();
        var processor = new RecordingOrderProcessor(publisher) { Mode = ManufacturingAgentMode.Off };

        await processor.ProcessAsync(new OrderPlacedChange(43661));

        Assert.Equal(new[] { "receipt:43661", "status:43661", "lookup:43661", "promotion:True" }, processor.Calls);
        Assert.DoesNotContain(publisher.Events, e => e.Group == "manufacturing-agent");
        Assert.Single(publisher.Events, e => e.Group == "orders");
    }

    [Fact]
    public async Task Orders_deleted_before_processing_skip_agent_and_promotion()
    {
        var processor = new RecordingOrderProcessor(new Publisher()) { StoredOrder = null };

        await processor.ProcessAsync(new OrderPlacedChange(43662));

        Assert.Equal(new[] { "receipt:43662", "status:43662", "lookup:43662" }, processor.Calls);
    }

    [Fact]
    public void Ces_order_parser_reads_documented_payloads_and_truncated_segments()
    {
        // Matches the documented JSON CloudEvent: data and eventrow.current are JSON strings, values are strings.
        var documented = OrderEvent("""{"SalesOrderID":"75124","CustomerID":"29825","OnlineOrderFlag":"1"}""", "75124");
        Assert.Equal(new OrderPlacedChange(75124, 29825, true), SqlChangeEventParser.ParseOrderPlacement(documented));

        var typed = OrderEvent("""{"SalesOrderID":75125,"CustomerID":11000,"OnlineOrderFlag":false}""", "75125");
        Assert.Equal(new OrderPlacedChange(75125, 11000, false), SqlChangeEventParser.ParseOrderPlacement(typed));

        // A truncated first segment still exposes the key in the eventsource header.
        var truncated = """{"operation":"INS","segmentindex":1,"finalsegment":false,"data":"{\"eventsource\":{\"schema\":\"Sales\",\"tbl\":\"SalesOrderHeader\",\"pkkey\":[{\"columnname\":\"SalesOrderID\",\"value\":\"75126\"}],\"transaction\":{""";
        Assert.Equal(new OrderPlacedChange(75126), SqlChangeEventParser.ParseOrderPlacement(truncated));

        Assert.Null(SqlChangeEventParser.ParseOrderPlacement(OrderEvent("{}", "not-a-number")));
    }

    [Fact]
    public async Task Database_changes_process_order_inserts_once_and_rethrow_failures_after_invalidating()
    {
        var publisher = new Publisher();
        var processor = new RecordingOrderProcessor(publisher);
        var trigger = new DatabaseChangeNotifications(
            publisher, processor, new NoOpShortageCleanup(), NullLogger<DatabaseChangeNotifications>.Instance);
        var row = """{"SalesOrderID":"75127","CustomerID":"29825","OnlineOrderFlag":"0"}""";

        await trigger.Run([Event(OrderEvent(row, "75127")), Event(OrderEvent(row, "75127")), Event(OrderEvent(row, "75127", "UPD"))]);

        Assert.Equal(new[] { "receipt:75127", "status:75127", "run:75127:29825", "agent:75127:run-75127", "promotion:False" },
            processor.Calls);
        Assert.Contains(publisher.Events, e => e.Group == "orders" && e.Payload.GetRawText() == "{\"event\":\"orders-changed\"}");

        processor.StatusFailuresRemaining = 1;
        var failing = OrderEvent("""{"SalesOrderID":"75128","CustomerID":"29825","OnlineOrderFlag":"1"}""", "75128");
        await Assert.ThrowsAsync<AggregateException>(() => trigger.Run([Event(failing)]));
        await trigger.Run([Event(failing)]);
        Assert.Single(processor.Calls, c => c == "receipt:75128");
        Assert.Single(processor.Calls, c => c == "status:75128");
    }

    private static Azure.Messaging.EventHubs.EventData Event(string body) => new(BinaryData.FromString(body));

    private static string OrderEvent(string currentRow, string key, string operation = "INS")
    {
        var data = JsonSerializer.Serialize(new
        {
            eventsource = new
            {
                db = "adventureworks", schema = "Sales", tbl = "SalesOrderHeader", cols = Array.Empty<object>(),
                pkkey = new[] { new { columnname = "SalesOrderID", value = key } }
            },
            eventrow = new { old = "{}", current = currentRow }
        });
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["specversion"] = "1.0",
            ["type"] = "com.microsoft.SQL.CES.DML.V1",
            ["operation"] = operation,
            ["segmentindex"] = 1,
            ["finalsegment"] = true,
            ["data"] = data
        });
    }
}
