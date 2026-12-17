using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AdventureWorks.Executive;
using api_functions.Functions;
using api_functions.Models;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;

namespace api_functions.Services;

/// <summary>Calls the Executive Advisor and the read-only A2A specialist using Foundry workload authentication.</summary>
public sealed class ReviewAgentClient(IConfiguration config, IHttpClientFactory clients, DefaultAzureCredential credential)
{
    /// <summary>Reads an endpoint setting and reports its name when deployment configuration is missing.</summary>
    private string Required(string key) => config[key] ?? throw new InvalidOperationException($"{key} is required.");

    /// <summary>Requests a bounded planning or synthesis summary through the hosted Responses endpoint.</summary>
    public async Task<string> AdviseAsync(BusinessReview review, string stage, string[] findings, string[] memory,
        CancellationToken ct)
    {
        var input = JsonSerializer.Serialize(new
        {
            stage, review.Scope.Objective, review.Scope.From, review.Scope.To, review.Scope.Departments, findings, memory
        }, JsonSerializerOptions.Web);
        var body = await ManufacturingAgentQueueTrigger.SendHostedRawAsync(clients, credential,
            Required("AI_FOUNDRY_PROJECT_ENDPOINT"), Required("EXECUTIVE_AGENT_ENDPOINT"), "executive-agent",
            AgentHttpClients.Executive, JsonSerializer.Serialize(new { input, stream = false }), ct);
        using var envelope = JsonDocument.Parse(body);
        var output = ManufacturingAgentQueueTrigger.ExtractFinalAgentText(envelope.RootElement, "Executive Advisor");
        using var result = JsonDocument.Parse(output);
        return Text(result.RootElement, "summary", 3000);
    }

    /// <summary>Requires a nonblank response field within the specified character limit.</summary>
    private static string Text(JsonElement element, string key, int limit)
    {
        var text = element.GetProperty(key).GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit) throw new InvalidDataException("Invalid review response.");
        return text;
    }

    /// <summary>Derives a department's cost from observed metrics, excluding empty samples and unpriced overtime.</summary>
    internal static CostEvidence? Cost(BusinessReview review, string department, Dictionary<string, decimal> metrics)
    {
        var (count, component) = department switch
        {
            "Finance" => ("purchaseOrders", "purchaseFreightCostUsd"),
            "People" => ("hourlyTimecards", "overtimePremiumCostUsd"),
            "Manufacturing" => ("completedWorkOrders", "scrapCostUsd"),
            _ => throw new ArgumentException("Unregistered department.")
        };
        if (metrics[count] <= 0 || department == "People" && metrics["unpricedOvertimeHours"] != 0) return null;
        return new($"{review.Id:N}:{component}", component, decimal.Round(metrics[component], 2));
    }

    /// <summary>Verifies the advertised department skill and sends one aggregate review request over native A2A.</summary>
    public async Task<ReviewTask> InvestigateAsync(BusinessReview review, string department,
        Dictionary<string, decimal> metrics, CancellationToken ct)
    {
        var endpoint = Required("REVIEW_SPECIALIST_A2A_ENDPOINT").TrimEnd('/');
        var project = Required("AI_FOUNDRY_PROJECT_ENDPOINT").TrimEnd('/');
        if (!McpServiceTokenProvider.MatchesEndpoint(project + "/agents/review-specialist/endpoint/protocols/a2a", endpoint))
            throw new InvalidOperationException("Unexpected A2A specialist endpoint.");
        var token = await credential.GetTokenAsync(new TokenRequestContext(["https://ai.azure.com/.default"]), ct);
        using var http = clients.CreateClient(AgentHttpClients.Executive);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        http.DefaultRequestHeaders.Add("A2A-Version", "1.0");
        var card = await http.GetFromJsonAsync<JsonElement>(endpoint + "/agentCard/v1.0", ct);
        if (!card.GetProperty("skills").EnumerateArray().Any(s => s.GetProperty("id").GetString() == department.ToLowerInvariant()) ||
            !card.GetProperty("supportedInterfaces").EnumerateArray().Any(i =>
                i.GetProperty("protocolBinding").GetString() == "JSONRPC" && i.GetProperty("protocolVersion").GetString() == "1.0"))
            throw new InvalidDataException("Expected specialist capability unavailable.");

        var timer = Stopwatch.StartNew();
        var contextId = review.Id.ToString("N");
        var id = contextId + "-" + department;
        var text = JsonSerializer.Serialize(new { department, review.Scope.From, review.Scope.To, metrics }, JsonSerializerOptions.Web);
        using var response = await http.PostAsJsonAsync(endpoint, new
        {
            jsonrpc = "2.0", id, method = "SendMessage",
            @params = new
            {
                message = new { messageId = id, contextId, role = "ROLE_USER", parts = new[] { new { text } } },
                configuration = new { returnImmediately = false }
            }
        }, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new ManufacturingAgentRateLimitedException(
                ManufacturingAgentRateLimitedException.ClampRetryAfter(response.Headers.RetryAfter?.Delta?.TotalSeconds));
        response.EnsureSuccessStatusCode();
        var rpc = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var cost = Cost(review, department, metrics);
        return Parse(rpc, contextId, department, timer.ElapsedMilliseconds) with { Costs = cost == null ? [] : [cost] };
    }

    /// <summary>Correlates a single A2A reply with its request and extracts bounded findings and optional usage.</summary>
    internal static ReviewTask Parse(JsonElement rpc, string context, string department, long duration)
    {
        if (rpc.TryGetProperty("error", out _) || rpc.GetProperty("jsonrpc").GetString() != "2.0" ||
            rpc.GetProperty("id").GetString() != context + "-" + department)
            throw new InvalidDataException("A2A failed or returned a different operation.");
        var message = rpc.GetProperty("result").GetProperty("message");
        if (message.GetProperty("contextId").GetString() != context || message.GetProperty("role").GetString() != "ROLE_AGENT" ||
            message.GetProperty("parts").GetArrayLength() != 1 || string.IsNullOrWhiteSpace(message.GetProperty("messageId").GetString()))
            throw new InvalidDataException("Invalid specialist message.");
        using var result = JsonDocument.Parse(message.GetProperty("parts")[0].GetProperty("text").GetString() ?? "");
        int? tokens = message.TryGetProperty("metadata", out var metadata) &&
            metadata.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("total_tokens", out var total) ? total.GetInt32() : null;
        return new(department, "Reported", Text(result.RootElement, "summary", 800),
            Text(result.RootElement, "recommendation", 800), "A2A 1.0 / JSON-RPC", duration, tokens,
            Activity.Current?.TraceId.ToString());
    }
}
