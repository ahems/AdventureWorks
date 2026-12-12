using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using api_functions.Models;
using api_functions.Functions;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctions.Tests;

public class ManufacturingActivityHistoryTests
{
    [Fact]
    public async Task Existing_array_contract_and_opt_in_paginated_contract_share_the_existing_route()
    {
        var table = new MemoryTable();
        var service = Service(table);
        await service.CreateRunAsync(123, 456, ManufacturingAgentMode.ReadOnly);
        var functions = new ManufacturingAgentRunFunctions(NullLogger<ManufacturingAgentRunFunctions>.Instance, service, null!);
        using var context = new FunctionTestContext("manufacturing-engineer", null, null);
        var recent = await functions.GetManufacturingAgentRuns(new Request(context, "?limit=5"));
        using var recentJson = await ReadResponse(recent);
        Assert.Equal(JsonValueKind.Array, recentJson.RootElement.ValueKind);
        Assert.Equal(123, recentJson.RootElement[0].GetProperty("salesOrderId").GetInt32());
        var history = await functions.GetManufacturingAgentRuns(new Request(context, "?history=true"));
        using var historyJson = await ReadResponse(history);
        Assert.Single(historyJson.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, historyJson.RootElement.GetProperty("nextCursor").ValueKind);
    }

    [Theory]
    [InlineData("?history=true&status=invalid")]
    [InlineData("?history=true&from=invalid")]
    [InlineData("?history=true&from=2026-12-03&to=2026-12-01")]
    [InlineData("?history=true&cursor=invalid")]
    [InlineData("?history=true&summary=true&to=2026-12-01")]
    public async Task Invalid_history_filters_are_bad_requests(string query)
    {
        var functions = new ManufacturingAgentRunFunctions(NullLogger<ManufacturingAgentRunFunctions>.Instance, Service(new MemoryTable()), null!);
        using var context = new FunctionTestContext("manufacturing-engineer", null, null);
        var result = await functions.GetManufacturingAgentRuns(new Request(context, query));
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    private static async Task<JsonDocument> ReadResponse(HttpResponseData response)
    {
        response.Body.Position = 0;
        return await JsonDocument.ParseAsync(response.Body);
    }

    [Fact]
    public async Task Large_details_round_trip_and_step_updates_replace_chunks_without_losing_evidence()
    {
        var table = new MemoryTable();
        var service = Service(table);
        var id = await service.CreateRunAsync(123, 456, ManufacturingAgentMode.ReadOnly);
        var summary = string.Concat(Enumerable.Repeat("Operational finding 😀. ", 9000));
        var evidence = JsonSerializer.Serialize(new { data = new string('x', 600_000) });
        await service.CompleteRunAsync(id, summary, ["check_inventory_availability"], null, null, evidence, """{"input_tokens":42}""");
        var run = (await service.ListRecentAsync(5)).Single();
        Assert.Equal(summary, run.FindingsSummary);
        Assert.Equal(evidence, run.ToolEvidenceJson);
        Assert.True(run.DetailChunkCount > 1);
        Assert.True(table.MaxStringBytes < 65_536);
        await service.AddStepAsync(id, "inventory", "Inventory verified");
        await service.CompleteStepAsync(id, "inventory");
        var updated = (await service.GetRunAsync(id))!;
        Assert.Equal(summary, updated.FindingsSummary);
        Assert.Equal(evidence, updated.ToolEvidenceJson);
        Assert.Contains("Inventory verified", updated.StepsJson);
        Assert.Equal(updated.DetailChunkCount, table.ChunkCount);
    }

    [Fact]
    public async Task Failed_runs_keep_reported_evidence_and_bound_redacted_errors()
    {
        var service = Service(new MemoryTable());
        var id = await service.CreateRunAsync(123, 456, ManufacturingAgentMode.ReadOnly);
        await service.RecordEvidenceAsync(id, """[{"name":"get_supply_quote","result":{"quantity":3}}]""", """{"input_tokens":12}""");
        await service.FailRunAsync(id, "password=secret-sentinel; " + new string('x', 100_000));
        var run = (await service.GetRunAsync(id))!;
        Assert.Equal("failed", run.Status);
        Assert.Contains("get_supply_quote", run.ToolEvidenceJson);
        Assert.Contains("12", run.MetricsJson);
        Assert.DoesNotContain("secret-sentinel", run.LastError);
        Assert.True(run.LastError!.Length <= 500);
    }

    [Fact]
    public async Task History_cursor_is_stable_and_filtered_search_can_continue_after_a_bounded_empty_segment()
    {
        var table = new MemoryTable();
        for (var i = 1; i <= 251; i++)
            table.Seed(new ManufacturingAgentRunEntity
            {
                RowKey = $"{i:D20}-{Guid.NewGuid()}", RunId = $"run-{i}",
                FindingsSummary = i == 251 ? "Need replenishment" : "Stock sufficient",
            });
        var service = Service(table);
        var page = await service.ListHistoryAsync(2, null, null, null, null, null);
        Assert.Equal(2, page.Items.Count);
        var older = await service.ListHistoryAsync(2, page.NextCursor, null, null, null, null);
        Assert.DoesNotContain(older.Items, row => page.Items.Any(first => row.RunId == first.RunId));
        var empty = await service.ListHistoryAsync(20, null, null, null, null, "REPLENISHMENT");
        Assert.Empty(empty.Items);
        Assert.NotNull(empty.NextCursor);
        var matching = await service.ListHistoryAsync(20, empty.NextCursor, null, null, null, "REPLENISHMENT");
        Assert.Equal("run-251", Assert.Single(matching.Items).RunId);
        Assert.Null(matching.NextCursor);
        await service.ListHistoryAsync(20, null, "completed", DateTimeOffset.Parse("2026-12-01Z"),
            DateTimeOffset.Parse("2026-12-03Z"), null);
        Assert.Contains("Status eq 'completed'", table.LastFilter);
        Assert.Contains("EnqueuedAt ge", table.LastFilter);
        Assert.Contains("EnqueuedAt lt", table.LastFilter);
    }

    [Fact]
    public void Tool_projection_keeps_operational_inputs_results_and_usage_but_not_private_data_or_reasoning()
    {
        using var doc = JsonDocument.Parse("""
          {"model":"routed-model","usage":{"input_tokens":12,"output_tokens":4,"total_tokens":16,
           "output_tokens_details":{"reasoning_tokens":3},"password":"usage-secret"},
           "output":[{"type":"reasoning","summary":"hidden-thought-sentinel"},
            {"type":"mcp_call","name":"get_order_details","call_id":"call-1","status":"completed",
             "arguments":"{\"salesOrderId\":123,\"authorization\":\"Bearer secret-sentinel\"}",
             "output":"{\"items\":[{\"ProductID\":776,\"quantity\":3,\"customer\":{\"Name\":\"customer-sentinel\",\"Email\":\"private@example.test\"}}],\"address\":\"address-sentinel\",\"password\":\"password-sentinel\"}"},
            {"type":"mcp_call","name":"get_supply_quote","output":"unstructured-private-sentinel"}]}
          """);
        var (evidence, metrics) = ManufacturingActivityEvidence.Extract(doc.RootElement);
        Assert.Contains("776", evidence);
        Assert.Contains("123", evidence);
        Assert.Contains("call-1", evidence);
        Assert.DoesNotContain("sentinel", evidence + metrics);
        Assert.DoesNotContain("private@example.test", evidence);
        Assert.Contains("routed-model", metrics);
        Assert.Contains("\"reasoning_tokens\":3", metrics);
        Assert.Contains("\"input_tokens\":12", metrics);
    }

    [Fact]
    public void Hosted_function_call_items_pair_with_outputs_and_keep_safety_stock_fields()
    {
        var result = JsonSerializer.Serialize(new { response =
            "Inventory Availability for: Frame\nAvailable quantity: 42 units\nSafety stock level: 100 units\nReorder point: 75 units\nStock status: below safety stock" });
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            output = new object[]
            {
                new { type = "function_call", name = "check_inventory_availability", call_id = "call-7", status = "completed", arguments = "{\"productId\":776}" },
                new { type = "function_call_output", call_id = "call-7", output = result },
                new { type = "message", content = Array.Empty<object>() },
            },
        }));
        var (evidence, _) = ManufacturingActivityEvidence.Extract(doc.RootElement);
        using var parsed = JsonDocument.Parse(evidence);
        var tool = Assert.Single(parsed.RootElement.EnumerateArray());
        Assert.Equal("check_inventory_availability", tool.GetProperty("name").GetString());
        Assert.Equal(776, tool.GetProperty("inputs").GetProperty("productId").GetInt32());
        Assert.Contains("Safety stock level: 100 units", tool.GetProperty("result").GetProperty("response").GetString());
    }

    [Fact]
    public async Task Range_usage_reads_usage_columns_without_detail_paging()
    {
        var table = new MemoryTable();
        var service = Service(table);
        var id = await service.CreateRunAsync(123, 456, ManufacturingAgentMode.ReadOnly);
        var evidence = JsonSerializer.Serialize(new { data = new string('x', 100_000) });
        await service.CompleteRunAsync(id, "done", null, null, null, evidence,
            """{"model":"chat","input_tokens":1000,"output_tokens":200,"cached_tokens":400}""");
        await service.CreateRunAsync(124, 456, ManufacturingAgentMode.ReadOnly);
        var usage = await service.ListHistoryUsageAsync("completed", DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal(new ManufacturingRunUsage("chat", 1000, 200, 400), Assert.Single(usage));
        Assert.Contains("Status eq 'completed'", table.LastFilter);
        Assert.Contains("EnqueuedAt ge", table.LastFilter);
    }

    [Fact]
    public void Chunk_boundaries_preserve_surrogates_and_full_length_redaction_does_not_clip_summaries()
    {
        var full = new string('x', ManufacturingAgentRunService.DetailChunkSize - 1) + "😀" + new string('y', 100_000);
        var chunks = ManufacturingAgentRunService.SplitDetails(full).ToArray();
        Assert.Equal(full, string.Concat(chunks));
        Assert.All(chunks, chunk => Assert.False(char.IsHighSurrogate(chunk[^1])));
        var safe = ManufacturingActivityEvidence.CleanText(full + " email=private@example.test password=secret-sentinel");
        Assert.Contains(new string('y', 100_000), safe);
        Assert.DoesNotContain("private@example.test", safe);
        Assert.DoesNotContain("secret-sentinel", safe);
        Assert.Contains("2026-12-01", ManufacturingActivityEvidence.CleanText("Due 2026-12-01."));
        Assert.DoesNotContain("customer-sentinel", ManufacturingActivityEvidence.CleanText("Customer: customer-sentinel"));
    }

    [Fact]
    public void Text_tool_results_keep_only_recognized_operational_numbers()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            output = new[] { new
            {
                type = "mcp_call", name = "get_supply_quote",
                output = JsonSerializer.Serialize(new { content = new[] { new { type = "text",
                    text = "Customer: private-sentinel\nRequested qty: 30\nStock available: 100\nTotal cost: $250.50\nAuthorization: Bearer secret-sentinel" } } }),
            } },
        }));
        var (evidence, _) = ManufacturingActivityEvidence.Extract(doc.RootElement);
        Assert.Contains("\"Requested qty\":30", evidence);
        Assert.Contains("\"Stock available\":100", evidence);
        Assert.Contains("\"Total cost\":250.50", evidence);
        Assert.DoesNotContain("sentinel", evidence);
    }

    [Fact]
    public void Foundry_response_wrapper_retains_safe_operational_prose_but_excludes_customer_and_sensitive_text()
    {
        const string inventory = "Inventory availability for Mountain Bike Frame\nProduct ID: 776\nFinished goods stock: 42 units.";
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            output = new[]
            {
                new { type = "mcp_call", name = "check_inventory_availability",
                    output = JsonSerializer.Serialize(new { response = inventory }) },
                new { type = "mcp_call", name = "get_order_details",
                    output = JsonSerializer.Serialize(new { response = "Customer: customer-sentinel\nEmail: private@example.test\nQty: 3" }) },
                new { type = "mcp_call", name = "get_supply_quote",
                    output = JsonSerializer.Serialize(new { response = "Authorization: Bearer secret-sentinel\nStock available: 100" }) },
            },
        }));
        var (evidence, _) = ManufacturingActivityEvidence.Extract(doc.RootElement);
        using var projected = JsonDocument.Parse(evidence);
        Assert.Equal(inventory, projected.RootElement[0].GetProperty("result").GetProperty("response").GetString());
        Assert.Contains("\"Qty\":3", evidence);
        Assert.Contains("\"Stock available\":100", evidence);
        Assert.DoesNotContain("sentinel", evidence);
        Assert.DoesNotContain("private@example.test", evidence);
    }

    private static ManufacturingAgentRunService Service(TableClient table) =>
        new(NullLogger<ManufacturingAgentRunService>.Instance, "https://unused.test", "https://unused.test", null!, table);

    private sealed class Request(FunctionContext context, string query) : HttpRequestData(context)
    {
        public override Stream Body { get; } = new MemoryStream();
        public override HttpHeadersCollection Headers { get; } = new();
        public override IReadOnlyCollection<IHttpCookie> Cookies => [];
        public override Uri Url { get; } = new("https://functions.example.test/api/manufacturing/agent-runs" + query);
        public override IEnumerable<System.Security.Claims.ClaimsIdentity> Identities => [];
        public override string Method => "GET";
        public override HttpResponseData CreateResponse() => new FunctionTestResponse(FunctionContext);
    }

    private sealed class MemoryTable : TableClient
    {
        private readonly Dictionary<(string, string), ITableEntity> _rows = [];
        public string? LastFilter { get; private set; }
        public int MaxStringBytes { get; private set; }
        public int ChunkCount => _rows.Values.Count(row => row is TableEntity);
        public void Seed(ITableEntity row) => _rows[(row.PartitionKey, row.RowKey)] = Copy(row);
        private static ITableEntity Copy(ITableEntity row)
        {
            if (row is TableEntity chunk)
                return new TableEntity(chunk.PartitionKey, chunk.RowKey) { ["Text"] = chunk.GetString("Text") };
            var clone = new ManufacturingAgentRunEntity();
            foreach (var property in typeof(ManufacturingAgentRunEntity).GetProperties()) property.SetValue(clone, property.GetValue(row));
            return clone;
        }
        public override AsyncPageable<T> QueryAsync<T>(Expression<Func<T, bool>> filter, int? maxPerPage = null,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default) =>
            Pages(_rows.Values.OfType<T>().Where(filter.Compile()).OrderBy(row => row.RowKey).Select(row => (T)Copy(row)));
        public override AsyncPageable<T> QueryAsync<T>(string? filter = null, int? maxPerPage = null,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            var before = Regex.Match(filter ?? "", "RowKey gt '([^']+)'");
            var status = Regex.Match(filter ?? "", "Status eq '([^']+)'");
            return Pages(_rows.Values.OfType<T>().Where(row => row.PartitionKey == "runs" &&
                (!before.Success || string.CompareOrdinal(row.RowKey, before.Groups[1].Value) > 0) &&
                (!status.Success || (row as ManufacturingAgentRunEntity)?.Status == status.Groups[1].Value))
                .OrderBy(row => row.RowKey).Select(row => (T)Copy(row)));
        }
        private static AsyncPageable<T> Pages<T>(IEnumerable<T> rows) where T : notnull =>
            AsyncPageable<T>.FromPages([Page<T>.FromValues(rows.ToArray(), null, new FakeResponse())]);
        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default) => Save(entity);
        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default) => Save(entity);
        private Task<Response> Save(ITableEntity entity)
        {
            var strings = entity is TableEntity chunk ? [chunk.GetString("Text")] :
                typeof(ManufacturingAgentRunEntity).GetProperties().Where(p => p.PropertyType == typeof(string))
                    .Select(p => (string?)p.GetValue(entity)).ToArray();
            MaxStringBytes = Math.Max(MaxStringBytes, strings.Max(s => s == null ? 0 : Encoding.Unicode.GetByteCount(s)));
            Seed(entity);
            return Task.FromResult<Response>(new FakeResponse());
        }
        public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue((T)Copy(_rows[(partitionKey, rowKey)]), new FakeResponse()));
        public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch = default,
            CancellationToken cancellationToken = default)
        {
            _rows.Remove((partitionKey, rowKey));
            return Task.FromResult<Response>(new FakeResponse());
        }
    }
    private sealed class FakeResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) { value = null; return false; }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? value) { value = null; return false; }
    }
}
