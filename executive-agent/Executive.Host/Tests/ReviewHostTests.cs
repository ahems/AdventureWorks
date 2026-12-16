extern alias native;

using System.Net.Http.Json;
using System.Text.Json;
using Azure.AI.AgentServer.Responses;
using Azure.AI.AgentServer.Responses.Models;
using Azure.Core;
using Microsoft.AspNetCore.Http;
using Xunit;
using Specialist = native::Specialist;
using ReviewModel = native::AdventureWorks.Reviews.ReviewModel;

public sealed class ReviewHostTests
{
    [Theory]
    [InlineData("plan", "Plan one scoped question")]
    [InlineData("synthesize", "Synthesize only supplied findings")]
    public async Task AdvisorUsesStageSpecificPromptAndReportsMeasuredUsage(string stage, string expected)
    {
        var input = $$"""
            {"stage":"{{stage}}","objective":"Check coverage","from":"2026-01-01","to":"2026-02-01","departments":["People"]}
            """;
        var transport = new ModelTransport();
        using var client = new HttpClient(transport);
        var advisor = new ExecutiveAdvisor(new(new("https://project.invalid/api/projects/demo"), "model", client, new Token()));
        var events = await advisor.CreateAsync(new(), new InputContext(input), default).ToArrayAsync();
        Assert.Contains(expected, transport.Instructions);
        var response = Assert.IsType<ResponseCompletedEvent>(events.Last()).Response;
        Assert.Equal(30, response.Usage.TotalTokens);
        Assert.Single(response.Output);
    }

    private sealed class InputContext(string input) : ResponseContext("resp_test")
    {
        public override Task<string> GetInputTextAsync(bool resolveReferences, CancellationToken cancellationToken)
            => Task.FromResult(input);
    }

    [Fact]
    public void AdvisorRejectsScopeChangesAndUnknownInstructions()
    {
        const string input = """
            {"stage":"plan","objective":"Check coverage","from":"2026-01-01","to":"2026-02-01","departments":["People"]}
            """;
        Assert.Equal("plan", ReviewInput.Parse(input).Stage);
        Assert.Throws<JsonException>(() => ReviewInput.Parse(input.Replace("plan", "execute")));
        Assert.Throws<JsonException>(() => ReviewInput.Parse(input.Replace("People", "Sales")));
        Assert.Throws<JsonException>(() => ReviewInput.Parse(input.Replace("2026-02", "2025-02")));
        Assert.Throws<JsonException>(() => ReviewInput.Parse(input.Replace("}", ",\"tools\":[]}")));
    }

    [Theory]
    [InlineData("People", """{"hourlyTimecards":7,"overtimeHours":3,"overtimePremiumCostUsd":41,"unpricedOvertimeHours":0,"publishedAssignments":8}""")]
    [InlineData("Finance", """{"salesOrders":3,"revenueUsd":6,"purchaseOrders":2,"purchaseFreightCostUsd":1,"netCashFlowUsd":-3,"cashEntries":4}""")]
    [InlineData("Manufacturing", """{"completedWorkOrders":3,"stockedUnits":10,"scrappedUnits":2,"scrapCostUsd":4,"lateWorkOrders":1,"demandHours":8,"currentInventoryUnits":25}""")]
    public async Task NativeReplyIsOneMessageWithMeasuredUsage(string department, string metrics)
    {
        var handler = new ModelTransport();
        var rpc = await SendAsync(department, metrics, handler);
        Assert.Equal(1, handler.Requests);
        Assert.Equal("rpc-id", rpc.GetProperty("id").GetString());
        var message = rpc.GetProperty("result").GetProperty("message");
        Assert.Equal("ROLE_AGENT", message.GetProperty("role").GetString());
        Assert.Equal("review-id", message.GetProperty("contextId").GetString());
        Assert.Equal(30, message.GetProperty("metadata").GetProperty("usage").GetProperty("total_tokens").GetInt32());
        using var result = JsonDocument.Parse(message.GetProperty("parts")[0].GetProperty("text").GetString()!);
        Assert.Equal("Check coverage.", result.RootElement.GetProperty("recommendation").GetString());
    }

    [Theory]
    [InlineData("""{"salesOrders":3,"revenueUsd":6,"purchaseOrders":2,"purchaseFreightCostUsd":1}""")]
    [InlineData("""{"hourlyTimecards":2,"overtimeHours":3,"overtimePremiumCostUsd":41,"unpricedOvertimeHours":0,"employeeId":123}""")]
    [InlineData("""{"hourlyTimecards":2,"overtimeHours":3,"overtimePremiumCostUsd":41,"unpricedOvertimeHours":"records"}""")]
    public async Task WrongDepartmentOrRecordFieldsNeverReachModel(string metrics)
    {
        var handler = new ModelTransport();
        var rpc = await SendAsync("People", metrics, handler);
        Assert.Equal(-32602, rpc.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, handler.Requests);
    }

    private static async Task<JsonElement> SendAsync(string department, string metrics, ModelTransport handler)
    {
        string text = $$"""{"department":"{{department}}","from":"2026-01-01","to":"2026-02-01","metrics":{{metrics}}}""";
        var rpc = new
        {
            jsonrpc = "2.0", id = "rpc-id", method = "SendMessage",
            @params = new
            {
                message = new { messageId = "request", contextId = "review-id", role = "ROLE_USER", parts = new[] { new { text } } },
                configuration = new { returnImmediately = false }
            }
        };
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(rpc));
        using var client = new HttpClient(handler);
        var model = new ReviewModel(new("https://project.invalid/api/projects/demo"), "model", client, new Token());
        var result = await Specialist.SendAsync(context.Request, model, default);
        return JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value, JsonSerializerOptions.Web);
    }

    private sealed class Token : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(new AccessToken("offline", DateTimeOffset.MaxValue));
    }

    private sealed class ModelTransport : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? Instructions { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var data = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Instructions = data.GetProperty("instructions").GetString();
            Assert.False(data.GetProperty("store").GetBoolean());
            Assert.False(data.TryGetProperty("tools", out _));
            var reply = data.GetProperty("text").GetProperty("format").GetProperty("schema").GetProperty("required").GetArrayLength() == 1
                ? """{"summary":"Limited evidence."}"""
                : """{"summary":"Limited evidence.","recommendation":"Check coverage."}""";
            return new HttpResponseMessage
            {
                Content = JsonContent.Create(new
                {
                    status = "completed",
                    output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = reply } } } },
                    usage = new { input_tokens = 20, output_tokens = 10, total_tokens = 30 }
                })
            };
        }
    }
}
