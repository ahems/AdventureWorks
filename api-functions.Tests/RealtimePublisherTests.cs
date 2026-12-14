using System.Net;
using System.Text.Json;
using api_functions.Functions;
using api_functions.Models;
using api_functions.Services;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctions.Tests;

public class RealtimePublisherTests
{
    private sealed class RecordingShortageCleanup : IWorkOrderShortageCleanup
    {
        public List<int> WorkOrderIds { get; } = [];

        public Task<int> RemoveShortagesForWorkOrderAsync(int workOrderId)
        {
            WorkOrderIds.Add(workOrderId);
            return Task.FromResult(1);
        }
    }

    private sealed class Publisher() : WebPubSubService(null, new DefaultAzureCredential(), NullLogger<WebPubSubService>.Instance)
    {
        public List<(string Group, JsonElement Payload)> Events { get; } = [];
        public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(5);
        protected override TimeSpan CoalesceWindow => Window;
        public override Task SendToGroupAsync(string group, object payload)
        {
            lock (Events) Events.Add((group,
                JsonSerializer.SerializeToElement(WebPubSubService.SanitizePayloadForGroup(group, payload))));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Coalesced_bursts_send_leading_and_one_trailing_event_per_key()
    {
        var publisher = new Publisher { Window = TimeSpan.FromMilliseconds(300) };
        for (var i = 0; i < 50; i++)
            await publisher.SendCoalescedAsync("warehouse", "awWarehouse", new { @event = "state-changed", n = i });
        await publisher.SendCoalescedAsync("warehouse", "other", new { @event = "state-changed", n = -1 });

        Assert.Equal(2, publisher.Events.Count);
        await Task.Delay(800);

        Assert.Equal(3, publisher.Events.Count);
        Assert.Equal(49, publisher.Events[^1].Payload.GetProperty("n").GetInt32());
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("unit-test-token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Transport(HttpStatusCode status, List<string> calls) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            calls.Add("persist");
            var response = new HttpResponseMessage(status);
            response.Headers.TryAddWithoutValidation("ETag", "\"test-etag\"");
            response.Content = new StringContent(status == HttpStatusCode.NoContent ? "" :
                "{\"odata.error\":{\"code\":\"UpdateConditionNotSatisfied\",\"message\":{\"lang\":\"en-US\",\"value\":\"conflict\"}}}");
            return Task.FromResult(response);
        }
    }

    [Theory]
    [InlineData("upsert")]
    [InlineData("update")]
    [InlineData("add")]
    [InlineData("delete")]
    public async Task Table_mutations_publish_after_success_without_row_contents(string operation)
    {
        var publisher = new Publisher();
        var calls = new List<string>();
        using var http = new HttpClient(new Transport(HttpStatusCode.NoContent, calls));
        var options = new TableClientOptions { Transport = new HttpClientTransport(http) };
        options.Retry.MaxRetries = 0;
        var client = new NotifyingTableClient(new Uri("https://unit.table.core.windows.net"), "shoppingSimulator",
            new Credential(), publisher, "shopping-simulator", options);
        var entity = new TableEntity("private-partition", "private-row") { ["CustomerName"] = "private-name" };
        switch (operation)
        {
            case "upsert": await client.UpsertEntityAsync(entity); break;
            case "update": await client.UpdateEntityAsync(entity, ETag.All); break;
            case "add": await client.AddEntityAsync(entity); break;
            case "delete": await client.DeleteEntityAsync(entity.PartitionKey, entity.RowKey); break;
        }
        Assert.Single(calls);
        var sent = Assert.Single(publisher.Events);
        Assert.Equal("shopping-simulator", sent.Group);
        Assert.Equal(operation, sent.Payload.GetProperty("changeType").GetString());
        Assert.Equal("state-changed", sent.Payload.GetProperty("event").GetString());
        Assert.DoesNotContain("private", sent.Payload.ToString());
    }

    [Fact]
    public async Task Failed_persistence_does_not_publish()
    {
        var publisher = new Publisher();
        using var http = new HttpClient(new Transport(HttpStatusCode.PreconditionFailed, []));
        var options = new TableClientOptions { Transport = new HttpClientTransport(http) };
        options.Retry.MaxRetries = 0;
        var client = new NotifyingTableClient(new Uri("https://unit.table.core.windows.net"), "awManufacturing",
            new Credential(), publisher, "manufacturing-ops", options);
        await Assert.ThrowsAsync<RequestFailedException>(() =>
            client.UpdateEntityAsync(new TableEntity("p", "r"), ETag.All));
        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task Order_group_publishers_emit_only_generic_invalidation_payloads()
    {
        var publisher = new Publisher();
        await publisher.SendToGroupAsync("orders", new
        {
            @event = "order-status-changed",
            salesOrderId = 123,
            customerId = 456,
            newStatus = 7,
        });

        var sent = Assert.Single(publisher.Events);
        Assert.Equal("orders", sent.Group);
        Assert.Equal("{\"event\":\"orders-changed\"}", sent.Payload.GetRawText());
    }

    [Theory]
    [InlineData(true, 0, "started")]
    [InlineData(true, 1, "progress")]
    [InlineData(false, 1, "terminal")]
    public async Task Review_generation_and_moderation_publish_after_persisted_lifecycle_changes(
        bool running, int processed, string changeType)
    {
        var publisher = new Publisher();
        var calls = new List<string>();
        using var http = new HttpClient(new Transport(HttpStatusCode.NoContent, calls));
        var options = new TableClientOptions { Transport = new HttpClientTransport(http) };
        options.Retry.MaxRetries = 0;
        var table = new TableClient(new Uri("https://unit.table.core.windows.net"), "reviewJobs", new Credential(), options);
        var reviews = new ReviewService("unused", "unused", publisher, table, table);
        await reviews.SaveVerifiedReviewsJobStateAsync(new VerifiedReviewsJobState
        {
            IsRunning = running,
            ProcessedCount = processed,
            ProductId = 123,
            ProductName = "private-name",
            LastError = "private-error"
        });
        await reviews.SaveReviewModerationJobStateAsync(new ReviewModerationJobState
        {
            IsRunning = running,
            ProcessedCount = processed,
            JobId = "job-id",
            LastError = "private-error"
        });
        Assert.Equal(2, calls.Count);
        Assert.Equal(2, publisher.Events.Count);
        Assert.Equal("generation-state-changed", publisher.Events[0].Payload.GetProperty("event").GetString());
        Assert.Equal("moderation-state-changed", publisher.Events[1].Payload.GetProperty("event").GetString());
        Assert.All(publisher.Events, sent =>
        {
            Assert.Equal("reviews", sent.Group);
            Assert.Equal(changeType, sent.Payload.GetProperty("changeType").GetString());
            Assert.DoesNotContain("private", sent.Payload.ToString());
        });
    }

    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    [InlineData("Canceled")]
    [InlineData("Terminated")]
    public async Task Durable_terminal_state_publishes_once_and_stops_observation(string status)
    {
        var publisher = new Publisher();
        var notifications = new UtilityLifecycleNotifications(publisher);
        var metadata = new OrchestrationMetadata("TranslateLanguageFile_Orchestrator", "instance-id")
        {
            RuntimeStatus = Enum.Parse<OrchestrationRuntimeStatus>(status),
            LastUpdatedAt = DateTimeOffset.UtcNow,
            SerializedInput = "private-input",
            SerializedOutput = "private-output"
        };
        await notifications.NotifyAndContinueAsync(new("instance-id", "translate-language-file", "Running"),
            metadata, _ => throw new InvalidOperationException("Terminal instances must not be requeued."));
        var sent = Assert.Single(publisher.Events);
        Assert.Equal("utilities", sent.Group);
        Assert.Equal(status, sent.Payload.GetProperty("changeType").GetString());
        Assert.Equal("instance-id", sent.Payload.GetProperty("instanceId").GetString());
        Assert.DoesNotContain("private", sent.Payload.ToString());
    }

    [Fact]
    public async Task Durable_start_publishes_after_observer_registration_and_not_on_registration_failure()
    {
        var publisher = new Publisher();
        var notifications = new UtilityLifecycleNotifications(publisher);
        var registered = false;
        await notifications.RegisterAndNotifyAsync(new("instance-id", "translate-language-file"),
            _ => { registered = true; Assert.Empty(publisher.Events); return Task.CompletedTask; });
        Assert.True(registered);
        Assert.Equal("Started", Assert.Single(publisher.Events).Payload.GetProperty("changeType").GetString());
        publisher.Events.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            notifications.RegisterAndNotifyAsync(new("instance-id", "translate-language-file"),
                _ => throw new InvalidOperationException("Registration failed")));
        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task Durable_progress_requeues_and_unchanged_state_does_not_publish_again()
    {
        var publisher = new Publisher();
        var notifications = new UtilityLifecycleNotifications(publisher);
        var metadata = new OrchestrationMetadata("GenerateProductNameEmbeddings_Orchestrator", "instance-id")
        {
            RuntimeStatus = OrchestrationRuntimeStatus.Running,
            LastUpdatedAt = DateTimeOffset.UtcNow
        };
        UtilityLifecycleNotifications.Notification? next = null;
        await notifications.NotifyAndContinueAsync(new("instance-id", "product-name-embeddings"), metadata,
            item => { next = item; return Task.CompletedTask; });
        Assert.Single(publisher.Events);
        await notifications.NotifyAndContinueAsync(next!, metadata, _ => Task.CompletedTask);
        Assert.Single(publisher.Events);
        var progressed = new OrchestrationMetadata(metadata.Name, metadata.InstanceId)
        {
            RuntimeStatus = metadata.RuntimeStatus,
            LastUpdatedAt = metadata.LastUpdatedAt.AddSeconds(1)
        };
        await notifications.NotifyAndContinueAsync(next!, progressed, _ => Task.CompletedTask);
        Assert.Equal(2, publisher.Events.Count);
    }

    [Fact]
    public async Task Direct_cart_insert_update_delete_publish_anonymous_invalidation()
    {
        var publisher = new Publisher();
        var trigger = NewChangeTrigger(publisher);
        await trigger.Run(new[] { "INS", "UPD", "DEL" }.Select(operation => ChangeEvent("Sales", "ShoppingCartItem", operation)).ToArray());
        var sent = Assert.Single(publisher.Events);
        Assert.Equal("orders", sent.Group);
        Assert.Equal("{\"event\":\"orders-changed\"}", sent.Payload.GetRawText());
        await trigger.Run([]);
        Assert.Single(publisher.Events);
    }

    [Theory]
    [InlineData("Production.ProductInventory", "manufacturing-ops,warehouse,supply-chain")]
    [InlineData("Production.ProductCostHistory", "manufacturing-ops,finance")]
    [InlineData("Production.ProductReview", "reviews")]
    [InlineData("Purchasing.Vendor", "supply-chain,warehouse")]
    [InlineData("Sales.SpecialOffer", "promotions")]
    public async Task Change_events_preserve_domain_groups(string entity, string groups)
    {
        var publisher = new Publisher();
        var parts = entity.Split('.');
        await NewChangeTrigger(publisher).Run([ChangeEvent(parts[0], parts[1], "UPD")]);
        Assert.Equal(groups.Split(','), publisher.Events.Select(e => e.Group));
    }

    [Fact]
    public async Task Unmapped_malformed_and_continuation_events_are_ignored()
    {
        var publisher = new Publisher();
        await NewChangeTrigger(publisher).Run([
            ChangeEvent("Private", "Unknown", "INS"),
            ChangeEvent("Sales", "ShoppingCartItem", "TRUNCATE"),
            ChangeEvent("Sales", "ShoppingCartItem", "INS", segmentIndex: 2),
            new Azure.Messaging.EventHubs.EventData(BinaryData.FromString("not json"))
        ]);
        Assert.Empty(publisher.Events);
    }

    [Fact]
    public async Task Ces_events_with_amqp_datetime_enqueue_annotations_publish_invalidation()
    {
        var publisher = new Publisher();
        var source = ChangeEvent("Production", "Location", "INS").GetRawAmqpMessage();
        source.MessageAnnotations["x-opt-enqueued-time"] = DateTime.UtcNow;
        var boundEvent = new Azure.Messaging.EventHubs.EventData(
            Azure.Core.Amqp.AmqpAnnotatedMessage.FromBytes(source.ToBytes()));

        await NewChangeTrigger(publisher).Run([boundEvent]);

        Assert.Equal(new[] { "manufacturing-ops", "warehouse" }, publisher.Events.Select(e => e.Group));
        Assert.All(publisher.Events, sent =>
        {
            Assert.Equal("database-changed", sent.Payload.GetProperty("event").GetString());
            Assert.Equal("Production.Location", sent.Payload.GetProperty("entity").GetString());
        });
    }

    [Fact]
    public void Ces_parser_reads_string_object_and_truncated_payloads()
    {
        Assert.Equal(new SqlChangeEvent("Production.WorkOrder", "Delete"),
            SqlChangeEventParser.Parse(ChangeEvent("Production", "WorkOrder", "DEL").EventBody.ToString()));
        Assert.Equal(new SqlChangeEvent("Sales.SpecialOffer", "Insert"), SqlChangeEventParser.Parse(
            """{"operation":"INS","segmentindex":0,"data":{"eventsource":{"schema":"Sales","tbl":"SpecialOffer"}}}"""));
        // A segmented message's first part carries a truncated data string; the header scan still finds the table.
        Assert.Equal(new SqlChangeEvent("Sales.SalesOrderDetail", "Update"), SqlChangeEventParser.Parse(
            """{"operation":"UPD","segmentindex":0,"finalsegment":false,"data":"{\"eventsource\":{\"db\":\"x\",\"schema\":\"Sales\",\"tbl\":\"SalesOrderDetail\",\"cols\":[{"""));
        Assert.Equal(new SqlChangeEvent("Sales.CurrencyRate", "Insert"), SqlChangeEventParser.Parse(
            """{"data":{"eventsource":{"schema":"Sales","tbl":"CurrencyRate"}}}""",
            new Dictionary<string, object> { ["ce_operation"] = "INS" }));
        Assert.Null(SqlChangeEventParser.Parse("""{"operation":"INS","data":{}}"""));
        Assert.Equal(42, SqlChangeEventParser.ParseDeletedWorkOrderId(
            """{"operation":"DEL","data":{"eventsource":{"schema":"Production","tbl":"WorkOrder","pkkey":[{"columnname":"WorkOrderID","value":"42"}]}}}"""));
        Assert.Equal(43, SqlChangeEventParser.ParseDeletedWorkOrderId(
            """{"operation":"DEL","data":"{\"eventsource\":{\"schema\":\"Production\",\"tbl\":\"WorkOrder\",\"pkkey\":[{\"columnname\":\"WorkOrderID\",\"value\":\"43\"}]},\"eventrow\":{\"old\":\"{}\"}}"}"""));
        Assert.Null(SqlChangeEventParser.ParseDeletedWorkOrderId("""{"operation":"DEL","data":{}}"""));
    }

    [Fact]
    public async Task Ces_work_order_deletes_clear_shortages_once_per_idempotent_batch()
    {
        var publisher = new Publisher();
        var cleanup = new RecordingShortageCleanup();
        var trigger = new DatabaseChangeNotifications(
            publisher, new RecordingOrderProcessor(publisher), cleanup,
            NullLogger<DatabaseChangeNotifications>.Instance);
        var deleted = WorkOrderDeleteEvent(42);

        await trigger.Run([deleted, deleted]);

        Assert.Equal(new[] { 42 }, cleanup.WorkOrderIds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Ces_first_segments_support_documented_and_live_numbering(int firstSegment)
    {
        var publisher = new Publisher();

        await NewChangeTrigger(publisher).Run([ChangeEvent("Production", "Location", "INS", firstSegment)]);

        Assert.Equal(new[] { "manufacturing-ops", "warehouse" }, publisher.Events.Select(e => e.Group));
        Assert.All(publisher.Events, sent =>
            Assert.Equal("Production.Location", sent.Payload.GetProperty("entity").GetString()));
    }

    private static DatabaseChangeNotifications NewChangeTrigger(Publisher publisher) =>
        new(publisher, new RecordingOrderProcessor(publisher), new RecordingShortageCleanup(),
            NullLogger<DatabaseChangeNotifications>.Instance);

    private static Azure.Messaging.EventHubs.EventData WorkOrderDeleteEvent(int workOrderId)
    {
        var cloudEvent = JsonSerializer.Serialize(new
        {
            operation = "DEL",
            segmentindex = 0,
            data = new
            {
                eventsource = new
                {
                    schema = "Production",
                    tbl = "WorkOrder",
                    pkkey = new[] { new { columnname = "WorkOrderID", value = workOrderId.ToString() } }
                },
                eventrow = new { old = "{}" }
            }
        });
        return new Azure.Messaging.EventHubs.EventData(BinaryData.FromString(cloudEvent));
    }

    private static Azure.Messaging.EventHubs.EventData ChangeEvent(string schema, string table, string operation, int segmentIndex = 0)
    {
        var data = JsonSerializer.Serialize(new
        {
            eventsource = new { db = "adventureworks", schema, tbl = table, cols = Array.Empty<object>() },
            eventrow = new { old = "{}", current = "{\"ShoppingCartItemID\":1}" }
        });
        var cloudEvent = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["specversion"] = "1.0",
            ["type"] = "com.microsoft.SQL.CES.DML.V1",
            ["operation"] = operation,
            ["segmentindex"] = segmentIndex,
            ["finalsegment"] = true,
            ["data"] = data
        });
        return new Azure.Messaging.EventHubs.EventData(BinaryData.FromString(cloudEvent));
    }

    [Fact]
    public void Deployed_worker_and_sql_listener_configuration_matches_the_runtime_contract()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "azure.yaml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var root = directory!.FullName;
        using var host = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "api-functions/host.json")));
        var durable = host.RootElement.GetProperty("extensions").GetProperty("durableTask");
        Assert.Equal("push-v1", durable.GetProperty("defaultVersion").GetString());
        Assert.Equal("CurrentOrOlder", durable.GetProperty("versionMatchStrategy").GetString());
        var infrastructure = File.ReadAllText(Path.Combine(root, "infra/modules/flex-api-functions.bicep"));
        // Orders arrive through CES, so nothing needs an always-ready Flex instance or the SQL trigger extension.
        Assert.DoesNotContain("alwaysReady", infrastructure);
        Assert.DoesNotContain("Extensions.Sql", File.ReadAllText(Path.Combine(root, "api-functions/api-functions.csproj")));
        var run = typeof(DatabaseChangeNotifications).GetMethod(nameof(DatabaseChangeNotifications.Run))!;
        Assert.Single(run.GetCustomAttributes(typeof(ExponentialBackoffRetryAttribute), false));
        var trigger = run.GetParameters().Single()
            .GetCustomAttributes(typeof(EventHubTriggerAttribute), false).Cast<EventHubTriggerAttribute>().Single();
        Assert.Equal("%SQL_CHANGES_EVENT_HUB%", trigger.EventHubName);
        Assert.Equal("EventHubConnection", trigger.Connection);
        foreach (var setting in new[] { "EventHubConnection__fullyQualifiedNamespace", "EventHubConnection__credential", "SQL_CHANGES_EVENT_HUB", "SQL_CHANGES_CONSUMER_GROUP" })
            Assert.Contains($"name: '{setting}'", infrastructure);
        var migration = File.ReadAllText(Path.Combine(root, "seed-job/sql/change-event-streaming.sql"));
        Assert.Contains("sp_create_event_stream_group", migration);
        Assert.DoesNotContain("TRIGGER", migration);
        Assert.DoesNotContain("ShoppingCartID", migration);
        var mappedEntities = DatabaseChangeNotifications.StreamedTables.Order().ToArray();
        var migratedEntities = System.Text.RegularExpressions.Regex.Matches(migration, @"\('([A-Za-z]+\.[A-Za-z]+)'\)")
            .Select(match => match.Groups[1].Value).Order().ToArray();
        Assert.Equal(mappedEntities, migratedEntities);
    }

    [Fact]
    public void Supply_bootstrap_batches_stock_and_avoids_per_order_speed_reads()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "azure.yaml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory.FullName, "api-functions/Services/SupplyChainService.cs"));
        var initialization = source.Split("public async Task InitializeAsync()", 2)[1]
            .Split("public async Task Force", 2)[0];
        Assert.Contains("stockBatch.Count == 100", initialization);
        Assert.Contains("stockBatch.Count > 0", initialization);
        Assert.Contains("SubmitTransactionAsync(stockBatch)", initialization);
        var pending = source.Split("private async Task ProcessHistoricalPendingOrdersAsync(", 2)[1]
            .Split("private async Task ProcessHistoricalApprovedOrdersAsync()", 2)[0];
        Assert.True(pending.IndexOf("GetEffectiveTimeScaleAsync()") < pending.IndexOf("for (int i = 0;"));
        var summaries = source.Split("public async Task<List<VendorSummary>> GetVendorSummariesAsync()", 2)[1]
            .Split("// ── Catalog", 2)[0];
        Assert.DoesNotContain("and VendorId eq", summaries);
        Assert.Contains("counts.Total, counts.InStock", summaries);
    }

    [Fact]
    public void Supply_replay_and_reset_are_bounded_idempotent_and_do_not_duplicate_lines()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "azure.yaml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory.FullName, "api-functions/Services/SupplyChainService.cs"));

        // BOM membership is a filter; joining it multiplies PO lines per parent assembly.
        Assert.DoesNotContain("INNER JOIN Production.BillOfMaterials bom", source);
        // RevisionNumber is tinyint.
        Assert.Matches(@"RevisionNumber = CASE WHEN (poh\.)?RevisionNumber < 255", source);
        Assert.DoesNotMatch(@"RevisionNumber = (poh\.)?RevisionNumber \+ 1", source);

        var replay = source.Split("private async Task ProcessHistoricalApprovedOrdersAsync()", 2)[1]
            .Split("// ── Vendor read", 2)[0];
        Assert.Contains("pending.GroupBy(r => (int)r.PurchaseOrderID)", replay);
        Assert.Contains("WHERE PurchaseOrderID = @Id AND Status = 2", replay);
        Assert.Contains("if (claimed == 0)", replay);
        Assert.Contains("PART_REPLAYED_APPROVED", replay);

        var reset = source.Split("public async Task ResetAsync()", 2)[1].Split("private async Task<List<string>> GetPartitionRowKeysAsync", 2)[0];
        Assert.Contains("GetPartitionRowKeysAsync(PART_REPLAYED_APPROVED)", reset);
        Assert.Contains("STRING_SPLIT(@Ids, ',')", reset);
        Assert.DoesNotContain("Production.BillOfMaterials", reset);

        var receive = source.Split("private async Task AddToSqlInventoryAsync(", 2)[1].Split("private async Task DirectInsertToSqlInventoryAsync(", 2)[0];
        Assert.True(receive.IndexOf("catch (Exception ex)") < receive.IndexOf("RecordPurchaseTransactionHistoryAsync"),
            "History failures after a queued receive must not trigger the direct-insert fallback.");
        Assert.Contains("ex.Number is 2627 or 2601", source);
    }
}
