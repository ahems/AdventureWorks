using System.Text.Json;
using AdventureWorks.Reviews;
using Azure.AI.AgentServer.Core;

var builder = AgentHost.CreateBuilder(args);
var project = ReviewModel.Register(builder);
var agent = builder.Configuration["FOUNDRY_AGENT_NAME"] ?? "review-specialist";
var url = $"{project.AbsoluteUri.TrimEnd('/')}/agents/{Uri.EscapeDataString(agent)}/endpoint/protocols/a2a";
builder.WebApplicationBuilder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32_768);
builder.RegisterProtocol("a2a", endpoints =>
{
    endpoints.MapGet("/a2a/.well-known/agent-card.json", () => Specialist.Card(url));
    endpoints.MapPost("/a2a", Specialist.SendAsync);
});
builder.Build().Run();

internal sealed record Evidence(string Department, DateOnly From, DateOnly To, Dictionary<string, decimal> Metrics);

internal static class Specialist
{
    private sealed record Skill(string Description, string[] Keys, string Guidance);
    private static readonly Dictionary<string, Skill> Skills = new()
    {
        ["Finance"] = new("Assess sales and purchase freight aggregates.",
            ["salesOrders", "revenueUsd", "purchaseOrders", "purchaseFreightCostUsd", "cashEntries", "netCashFlowUsd"],
            "Sales exclude rejected and cancelled orders. Cash excludes opening balances. Neither measures margin."),
        ["People"] = new("Assess aggregate workforce overtime costs.",
            ["hourlyTimecards", "overtimeHours", "overtimePremiumCostUsd", "unpricedOvertimeHours", "publishedAssignments"],
            "Only approved/corrected hourly timecards, suppressed under five staff. Premium is estimated at half-rate, not total pay. Any unpriced overtime makes it incomplete. Assignments are not hours."),
        ["Manufacturing"] = new("Assess completed production and scrap aggregates.",
            ["completedWorkOrders", "stockedUnits", "scrappedUnits", "scrapCostUsd", "lateWorkOrders", "demandHours", "currentInventoryUnits"],
            "Inventory is a current snapshot, not historical. Demand is in hours. Scrap uses standard value for completed work orders, not actual routing labor or total costs.")
    };

    public static object Card(string url) => new
    {
        name = "AdventureWorks Review Specialist",
        description = "Read-only analysis of one department's supplied aggregate metrics for a date range.",
        version = "1.0.0",
        supportedInterfaces = new[] { new { url, protocolBinding = "JSONRPC", protocolVersion = "1.0" } },
        capabilities = new { streaming = false, pushNotifications = false, extendedAgentCard = false },
        defaultInputModes = new[] { "text/plain" },
        defaultOutputModes = new[] { "text/plain" },
        skills = Skills.Select(pair => new
        {
            id = pair.Key.ToLowerInvariant(), name = pair.Key, description = pair.Value.Description,
            tags = new[] { "aggregate", "read-only" }
        })
    };

    public static Evidence ParseEvidence(JsonElement parameters)
    {
        var message = parameters.GetProperty("message");
        var parts = message.GetProperty("parts");
        if (string.IsNullOrWhiteSpace(message.GetProperty("messageId").GetString())
            || message.GetProperty("role").GetString() != "ROLE_USER" || message.TryGetProperty("taskId", out _)
            || parts.GetArrayLength() != 1 || parts[0].EnumerateObject().Count() != 1)
            throw new JsonException();
        var text = parts[0].GetProperty("text").GetString();
        var input = JsonSerializer.Deserialize<Evidence>(text ?? "", ReviewModel.Json);
        if (input is null || input.From == default || input.To < input.From
            || !Skills.TryGetValue(input.Department, out var skill) || input.Metrics.Count != skill.Keys.Length
            || !skill.Keys.All(input.Metrics.ContainsKey))
            throw new JsonException();
        return input;
    }

    // A one-shot A2A Message needs no user-isolated task store. Functions retains all review state.
    public static async Task<IResult> SendAsync(HttpRequest request, ReviewModel model, CancellationToken ct)
    {
        object? id = null;
        IResult Error(int code, string message) => Results.Json(new { jsonrpc = "2.0", id, error = new { code, message } });
        Evidence evidence;
        string? contextId;
        try
        {
            var rpc = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, ReviewModel.Json, ct);
            if (rpc.ValueKind != JsonValueKind.Object || !rpc.TryGetProperty("id", out var rpcId)
                || rpcId.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)
                || !rpc.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
                return Error(-32600, "Invalid Request");
            id = rpcId;
            if (rpc.GetProperty("method").GetString() != "SendMessage")
                return Error(-32601, "Method not found");
            var parameters = rpc.GetProperty("params");
            evidence = ParseEvidence(parameters);
            contextId = parameters.GetProperty("message").TryGetProperty("contextId", out var context)
                ? context.GetString() : null;
        }
        catch (JsonException) when (id is null) { return Error(-32700, "Parse error"); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Error(-32602, "Invalid aggregate review parameters");
        }

        try
        {
            var result = await model.GenerateAsync($"""
                You are the read-only {evidence.Department} review specialist. {Skills[evidence.Department].Guidance}
                Use only supplied metrics for this period. A zero observation count means missing evidence, not zero cost.
                Explain limitations. Never infer trends, causation, gross margin or savings. No individual records.
                Return JSON with a concise summary and one recommendation for a human to investigate, each under 500
                characters. Cite exact metric names for quantitative claims. Never execute or claim to execute actions.
                """, evidence, ["summary", "recommendation"], 800, ct);
            var message = new
            {
                messageId = Guid.NewGuid().ToString(),
                contextId = contextId ?? Guid.NewGuid().ToString(),
                role = "ROLE_AGENT",
                parts = new[] { new { text = result.Text } },
                metadata = new
                {
                    usage = result.Usage is { } usage ? new
                    {
                        input_tokens = usage.InputTokens,
                        output_tokens = usage.OutputTokens,
                        total_tokens = usage.TotalTokens
                    } : null
                }
            };
            return Results.Json(new { jsonrpc = "2.0", id, result = new { message } });
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            return Results.Json(new { jsonrpc = "2.0", id, error = new { code = -32029, message = "Model capacity unavailable" } },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Error(-32603, "Specialist analysis unavailable");
        }
    }
}
