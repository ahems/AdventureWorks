using System.Text;
using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using api_functions.Services;
using Xunit;

namespace ApiFunctions.Tests;

public class ActivityHistoryTests
{
    [Fact]
    public void Expired_promotion_ids_are_distinct_across_culture_rows()
    {
        // Sales.SpecialOffer is keyed by (SpecialOfferID, CultureID); without DISTINCT the history
        // reported each expired offer once per culture (e.g. "Expired 92" for 4 offers).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AdventureWorks.sln"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "api-functions", "Services", "SpecialOfferService.cs"));
        Assert.Contains("SELECT DISTINCT SpecialOfferID FROM @ExpiredIds", source);
    }

    [Fact]
    public async Task Range_summary_totals_priced_usage_and_counts_unpriced_activities()
    {
        TableEntity Row(string? model, int? input, int? output, int? cached = null)
        {
            var row = new TableEntity("results", Guid.NewGuid().ToString("N"));
            new ActivityUsage(model, input, output, cached, null).WriteTo(row);
            return row;
        }
        var rows = AsyncPageable<TableEntity>.FromPages([Page<TableEntity>.FromValues(
            [Row("gpt-6.1-terra", 10_000, 1_000, 4_000), Row("gpt-6.1-terra", 1_000_000, 0),
             Row("unpriced-model", 500, 50), new TableEntity("results", "legacy")], null, new TestResponse())]);
        var pricing = new ModelPricingService(new PricesClientFactory(), new Azure.Identity.DefaultAzureCredential(), null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ModelPricingService>.Instance);

        var summary = await ActivityHistoryService.SummarizeAsync(rows, pricing);

        Assert.Equal(new ActivityHistorySummary(4, 2, 1.0112m), summary);
    }

    private sealed class PricesClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new PricesHandler());
    }

    private sealed class PricesHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var items = Uri.UnescapeDataString(request.RequestUri!.Query).Contains("Model Router") ? "" : """
                {"productName":"Azure OpenAI GPT6","meterName":"61 terra ShortCo Inp Std Gl 1M Tokens","unitOfMeasure":"1M","retailPrice":1.00},
                {"productName":"Azure OpenAI GPT6","meterName":"61 terra ShortCo Cd Inp Std Gl 1M Tokens","unitOfMeasure":"1M","retailPrice":0.05},
                {"productName":"Azure OpenAI GPT6","meterName":"61 terra ShortCo Opt std Gl 1M Tokens","unitOfMeasure":"1M","retailPrice":5.00}
                """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"Items\":[{items}],\"NextPageLink\":null}}"),
            });
        }
    }

    [Theory]
    [InlineData("  Credit card saved: Distinguish ****4928", "  Payment card saved (details excluded from history)")]
    [InlineData("  Phone saved: +1 555 0100", "  Phone number saved (details excluded from history)")]
    [InlineData("Creating new customer: Jo Doe (jo@example.com)", null)]
    [InlineData("Order created: SalesOrderID=75181", "Order created: SalesOrderID=75181")]
    public void Order_timeline_history_excludes_contact_payment_and_customer_details(string message, string? expected)
        => Assert.Equal(expected, ActivityEvidence.OrderTimelineMessage(message));

    [Fact]
    public async Task Saved_detail_rows_can_be_read_after_reloading_and_missing_chunks_fail_explicitly()
    {
        var table = new HistoryTable();
        var text = new string('x', 100_000);
        await ActivityHistoryService.SaveDetailsAsync(table, "activity-1", new { decisionSummary = text });
        var stored = await ActivityHistoryService.GetDetailsAsync(table, "activity-1");
        Assert.Equal(text, stored!.Value.GetProperty("decisionSummary").GetString());
        Assert.All(table.Rows.Values.Where(row => row.PartitionKey == "activity-details"),
            row => Assert.InRange(Encoding.Unicode.GetByteCount(row.GetString("Json")!), 1, 64 * 1024));
        table.Rows.Remove(("activity-details", "activity-1-000001"));
        await Assert.ThrowsAsync<RequestFailedException>(() => ActivityHistoryService.GetDetailsAsync(table, "activity-1"));
    }

    [Fact]
    public void Long_evidence_round_trips_without_table_property_clipping()
    {
        var text = string.Concat(Enumerable.Repeat("Full detailed result \U0001F680 ", 50_000));
        var chunks = ActivityHistoryService.SplitDetails(new { decisionSummary = text });
        Assert.True(chunks.Count > 10);
        Assert.All(chunks, chunk => Assert.InRange(Encoding.Unicode.GetByteCount(chunk), 1, 64 * 1024));
        using var document = JsonDocument.Parse(string.Concat(chunks));
        Assert.Equal(text, document.RootElement.GetProperty("decisionSummary").GetString());
    }

    [Fact]
    public void Tool_evidence_retains_catalog_data_but_excludes_customer_and_secret_fields()
    {
        using var safe = JsonDocument.Parse("""
            {"type":"mcp_call","name":"get_product_details","call_id":"call-1","status":"completed",
             "arguments":"{\"productId\":42,\"authorization\":\"Bearer secret-value\"}",
             "output":"{\"ProductID\":42,\"Name\":\"Helmet\",\"ListPrice\":100,\"CustomerEmail\":\"private@example.com\",\"Password\":\"secret-value\"}"}
            """);
        var call = ActivityEvidence.CaptureTool(safe.RootElement);
        Assert.Equal(42, call.Arguments!["productId"]!.GetValue<int>());
        Assert.Equal("Helmet", call.Result!["Name"]!.GetValue<string>());
        var serialized = JsonSerializer.Serialize(call);
        Assert.DoesNotContain("secret-value", serialized);
        Assert.DoesNotContain("private@example.com", serialized);

        using var privateTool = JsonDocument.Parse("""
            {"name":"generate_random_customer","arguments":"{}","output":"{\"password\":\"sensitive\",\"address\":\"private\"}"}
            """);
        var excluded = ActivityEvidence.CaptureTool(privateTool.RootElement);
        Assert.Null(excluded.Arguments);
        Assert.Null(excluded.Result);
        Assert.Contains("sensitive", excluded.OmissionReason);
    }

    [Fact]
    public void Unstructured_tool_output_is_explicitly_unavailable_not_saved_as_private_text()
    {
        using var tool = JsonDocument.Parse("""
            {"name":"search_products","output":"Customer lives at 123 Private Road; password hidden-value"}
            """);
        var call = ActivityEvidence.CaptureTool(tool.RootElement);
        Assert.Null(call.Result);
        Assert.NotNull(call.OmissionReason);
        Assert.DoesNotContain("Private Road", JsonSerializer.Serialize(call));
    }

    [Fact]
    public void Catalog_tools_retain_their_real_human_readable_mcp_results()
    {
        using var tool = JsonDocument.Parse("""
            {"name":"get_product_details","arguments":"{\"productId\":42}",
             "output":"{\"response\":\"Helmet\\nPrice: $100.00\\nColor: Black\"}"}
            """);
        var call = ActivityEvidence.CaptureTool(tool.RootElement);
        Assert.Contains("Price: $100.00", call.Result!.ToJsonString());
        Assert.Equal(42, call.Arguments!["productId"]!.GetValue<int>());
    }

    private sealed class HistoryTable : TableClient
    {
        public Dictionary<(string, string), TableEntity> Rows { get; } = [];
        public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            var row = Assert.IsType<TableEntity>(entity);
            Rows[(row.PartitionKey, row.RowKey)] = row;
            return Task.FromResult<Response>(new TestResponse());
        }
        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            var row = Assert.IsAssignableFrom<T>(Rows[(partitionKey, rowKey)]);
            return Task.FromResult<NullableResponse<T>>(Response.FromValue(row, new TestResponse()));
        }
        public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            if (!Rows.TryGetValue((partitionKey, rowKey), out var row)) throw new RequestFailedException(404, "Missing chunk.");
            return Task.FromResult(Response.FromValue(Assert.IsAssignableFrom<T>(row), new TestResponse()));
        }
    }

    private sealed class TestResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) { value = null; return false; }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values) { values = null; return false; }
    }
}
