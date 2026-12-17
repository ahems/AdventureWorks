using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// HTTP endpoints for the manufacturing agent run activity feed and queue management.
///
/// GET    /api/manufacturing/agent-runs?limit=20    – Recent runs (newest first), for the UI activity feed.
/// POST   /api/manufacturing/agent-runs/{id}/step   – Step callback: hosted agent posts progress updates here.
/// GET    /api/manufacturing/agent-queue-status     – Queue depth, poison depth, drain estimate.
/// DELETE /api/manufacturing/agent-queue            – Clear all pending messages from the main queue.
/// DELETE /api/manufacturing/agent-queue/poison     – Clear the poison (permanently failed) queue.
/// </summary>
public class ManufacturingAgentRunFunctions
{
    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    private readonly ILogger<ManufacturingAgentRunFunctions> _logger;
    private readonly ManufacturingAgentRunService _runService;
    private readonly WebPubSubService _webPubSub;
    private readonly ModelPricingService? _pricing;
    private readonly string? _agentDeployment;
    private readonly ManufacturingProposalService? _proposals;
    private readonly CatalogNameService? _catalogNames;

    public ManufacturingAgentRunFunctions(
        ILogger<ManufacturingAgentRunFunctions> logger,
        ManufacturingAgentRunService runService,
        WebPubSubService webPubSub,
        ModelPricingService? pricing = null,
        IConfiguration? configuration = null,
        ManufacturingProposalService? proposals = null,
        CatalogNameService? catalogNames = null)
    {
        _logger     = logger;
        _runService = runService;
        _webPubSub  = webPubSub;
        _pricing    = pricing;
        _proposals  = proposals;
        _catalogNames = catalogNames;
        // The hosted agent runs on the chat deployment (azure.yaml AZURE_AI_MODEL_DEPLOYMENT_NAME).
        _agentDeployment = configuration?["chatGptDeploymentName"];
    }

    // ── GET /api/manufacturing/agent-runs ─────────────────────────────────────

    [Function(nameof(GetManufacturingAgentRuns))]
    public async Task<HttpResponseData> GetManufacturingAgentRuns(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "manufacturing/agent-runs")]
        HttpRequestData req)
    {
        var limitStr = req.Query["limit"];
        var limit    = int.TryParse(limitStr, out var l) ? Math.Clamp(l, 1, 100) : 20;

        var history = string.Equals(req.Query["history"], "true", StringComparison.OrdinalIgnoreCase);
        ManufacturingActivityPage? page = null;
        if (history)
        {
            var status = req.Query["status"];
            var before = req.Query["cursor"] ?? req.Query["before"];
            if ((!string.IsNullOrEmpty(status) && status is not ("pending" or "running" or "retrying" or "completed" or "failed" or ManufacturingAgentRunService.AttentionStatus)) ||
                (before != null && !System.Text.RegularExpressions.Regex.IsMatch(before, @"\A\d{20}-[0-9a-fA-F-]{36}\z")) ||
                !TryDate(req.Query["from"], out var from) || !TryDate(req.Query["to"], out var to) ||
                (from.HasValue && to.HasValue && from >= to) || (req.Query["search"]?.Length ?? 0) > 200)
                return req.CreateResponse(HttpStatusCode.BadRequest);
            if (string.Equals(req.Query["summary"], "true", StringComparison.OrdinalIgnoreCase))
            {
                if (before != null || to.HasValue || !string.IsNullOrEmpty(req.Query["search"]))
                    return req.CreateResponse(HttpStatusCode.BadRequest);
                var usage = await _runService.ListHistoryUsageAsync(status, from);
                decimal total = 0;
                var priced = 0;
                foreach (var run in usage)
                    if (await EstimateCostAsync(run) is { } cost) { total += cost.EstimatedUsd; priced++; }
                var summary = req.CreateResponse(HttpStatusCode.OK);
                await summary.WriteAsJsonAsync(new { RunCount = usage.Count, PricedRunCount = priced, EstimatedUsd = total });
                return summary;
            }
            page = await _runService.ListHistoryAsync(limit, before, status, from, to, req.Query["search"]);
        }
        var runs = page?.Items ?? await _runService.ListRecentAsync(limit);
        var response = req.CreateResponse(HttpStatusCode.OK);
        var costs = new Dictionary<string, ModelCostEstimate?>();
        foreach (var run in runs)
            costs[run.RunId] = await EstimateCostAsync(run.InputTokens.HasValue || run.OutputTokens.HasValue
                ? new(run.Model, run.InputTokens, run.OutputTokens, run.CachedTokens)
                : ManufacturingAgentRunService.ReadUsage(run.MetricsJson));
        var proposalsByRun = await LoadProposalsAsync(runs);
        var names = new Dictionary<string, CatalogNames>();
        if (_catalogNames is not null)
            foreach (var run in runs)
                names[run.RunId] = await ResolveNamesAsync(run, proposalsByRun.GetValueOrDefault(run.RunId));
        object ToDto(ManufacturingAgentRunEntity r) => new
        {
            r.RunId,
            r.SalesOrderId,
            r.CustomerId,
            ModeLabel   = ((ManufacturingAgentMode)r.Mode).ToString(),
            r.Status,
            r.EnqueuedAt,
            r.StartedAt,
            r.CompletedAt,
            FindingsSummary = SafeText(r.FindingsSummary),
            ToolsUsed       = DeserializeStringArray(r.ToolsUsed),
            ProposalIds     = DeserializeStringArray(r.ProposalIds),
            ActionsExecuted = DeserializeStringArray(r.ActionsExecuted)?.Select(ManufacturingActivityEvidence.CleanText),
            Steps           = DeserializeSteps(r.StepsJson),
            ToolEvidence    = DeserializeDetail(r.ToolEvidenceJson),
            Metrics         = DeserializeDetail(r.MetricsJson),
            EstimatedCost   = costs.GetValueOrDefault(r.RunId),
            Attention       = ManufacturingAttentionItem.Deserialize(r.AttentionJson),
            Proposals       = proposalsByRun.GetValueOrDefault(r.RunId)?.OrderBy(p => p.CreatedAt).Select(p => new
            {
                p.ProposalId,
                p.Type,
                p.ProductId,
                p.Qty,
                p.VendorId,
                Rationale = SafeText(p.Rationale),
                p.Status,
                Outcome = ManufacturingProposalService.Outcome(p),
                p.DecisionRecommendation,
                p.CreatedAt,
                p.ActionedAt,
                ExecutionResult = SafeText(p.ExecutionResult),
            }),
            Names           = names.GetValueOrDefault(r.RunId),
            r.RetryCount,
            r.RetryAfterUtc,
            LastError = SafeText(r.LastError),
            r.WaitingForModelCapacity,
        };
        if (history)
            await response.WriteAsJsonAsync(new { Items = runs.Select(ToDto), page!.NextCursor });
        else
            await response.WriteAsJsonAsync(runs.Select(ToDto));
        return response;
    }

    // ── POST /api/manufacturing/agent-runs/{id}/step ──────────────────────────

    [Function(nameof(PostManufacturingAgentStep))]
    public async Task<HttpResponseData> PostManufacturingAgentStep(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "manufacturing/agent-runs/{id}/step")]
        HttpRequestData req,
        string id)
    {
        string body;
        try { body = await new StreamReader(req.Body).ReadToEndAsync(); }
        catch { return req.CreateResponse(HttpStatusCode.BadRequest); }

        ManufacturingAgentStepUpdate? update;
        try { update = JsonSerializer.Deserialize<ManufacturingAgentStepUpdate>(body, JsonOpts); }
        catch { return req.CreateResponse(HttpStatusCode.BadRequest); }

        if (update == null || string.IsNullOrEmpty(update.Key) || !System.Text.RegularExpressions.Regex.IsMatch(update.Key, @"\A[A-Za-z0-9_.-]{1,160}\z") ||
            (update.Status != "started" && update.Status != "completed") ||
            (update.Status == "started" && string.IsNullOrEmpty(update.Label)))
            return req.CreateResponse(HttpStatusCode.BadRequest);

        if (update.Status == "started")
            await _runService.AddStepAsync(id, update.Key, update.Label);
        else if (update.Status == "completed")
            await _runService.CompleteStepAsync(id, update.Key);

        await _webPubSub.SendToGroupAsync("manufacturing-agent", new
        {
            @event = "step-updated",
            runId = id,
            key = update.Key,
            status = update.Status
        });

        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    // ── GET /api/manufacturing/agent-queue-status ─────────────────────────────

    [Function(nameof(GetManufacturingAgentQueueStatus))]
    public async Task<HttpResponseData> GetManufacturingAgentQueueStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "manufacturing/agent-queue-status")]
        HttpRequestData req)
    {
        var status   = await _runService.GetQueueStatusAsync();
        var response = req.CreateResponse(HttpStatusCode.OK);
        await response.WriteAsJsonAsync(status);
        return response;
    }

    // ── DELETE /api/manufacturing/agent-queue ─────────────────────────────────

    [Function(nameof(ClearManufacturingAgentQueue))]
    public async Task<HttpResponseData> ClearManufacturingAgentQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "manufacturing/agent-queue")]
        HttpRequestData req)
    {
        await _runService.ClearQueueAsync();
        _logger.LogInformation("[AgentRun] Main agent queue cleared via API.");
        await _webPubSub.SendToGroupAsync("manufacturing-agent", new { @event = "queue-cleared" });
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    // ── DELETE /api/manufacturing/agent-queue/poison ──────────────────────────

    [Function(nameof(ClearManufacturingAgentPoisonQueue))]
    public async Task<HttpResponseData> ClearManufacturingAgentPoisonQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "manufacturing/agent-queue/poison")]
        HttpRequestData req)
    {
        await _runService.ClearPoisonQueueAsync();
        _logger.LogInformation("[AgentRun] Poison queue cleared via API.");
        await _webPubSub.SendToGroupAsync("manufacturing-agent", new { @event = "poison-queue-cleared" });
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<Dictionary<string, List<ManufacturingProposalEntity>>> LoadProposalsAsync(
        IReadOnlyCollection<ManufacturingAgentRunEntity> runs)
    {
        var withProposals = runs.Where(r => !string.IsNullOrEmpty(r.ProposalIds))
            .Select(r => (r.RunId, r.StartedAt ?? r.EnqueuedAt, r.CompletedAt ?? DateTimeOffset.UtcNow))
            .ToList();
        if (_proposals is null || withProposals.Count == 0) return new();
        try { return await _proposals.ListForRunsAsync(withProposals); }
        catch (Azure.RequestFailedException ex)
        {
            // Outcomes are supplementary; the activity itself must still load.
            _logger.LogWarning("[AgentRun] Proposal outcomes unavailable (HTTP {Status}).", ex.Status);
            return new();
        }
    }

    private Task<CatalogNames> ResolveNamesAsync(ManufacturingAgentRunEntity run, List<ManufacturingProposalEntity>? proposals)
    {
        var attention = ManufacturingAttentionItem.Deserialize(run.AttentionJson);
        var texts = new List<string?> { run.FindingsSummary };
        texts.AddRange(DeserializeStringArray(run.ActionsExecuted) ?? []);
        texts.AddRange(attention.SelectMany(a => new[] { a.Reason, a.SuggestedAction }));
        texts.AddRange(proposals?.SelectMany(p => new[] { p.Rationale, p.ExecutionResult }) ?? []);
        var productIds = attention.SelectMany(a => new[] { a.ProductId, a.ComponentId }).OfType<int>()
            .Concat(proposals?.Select(p => p.ProductId) ?? []);
        var vendorIds = proposals?.Select(p => int.TryParse(p.VendorId, out var v) ? v : (int?)null).OfType<int>() ?? [];
        return _catalogNames!.ResolveAsync(texts, productIds, vendorIds);
    }

    private static bool TryDate(string? text, out DateTimeOffset? result)
    {
        result = null;
        if (string.IsNullOrEmpty(text)) return true;
        if (!DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        result = parsed.ToUniversalTime();
        return true;
    }

    private async Task<ModelCostEstimate?> EstimateCostAsync(ManufacturingRunUsage usage)
    {
        if (_pricing is null || (usage.InputTokens is null && usage.OutputTokens is null)) return null;
        return await _pricing.EstimateAsync(usage.Model ?? _agentDeployment,
            usage.InputTokens, usage.OutputTokens, usage.CachedTokens);
    }

    private static JsonElement? DeserializeDetail(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return null; }
    }

    private static string? SafeText(string? text) => text == null ? null : ManufacturingActivityEvidence.CleanText(text);

    private static string[]? DeserializeStringArray(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<string[]>(json); }
        catch { return null; }
    }

    private static object? DeserializeSteps(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<AgentStep[]>(json, JsonOpts)?
            .Select(step => step with { Label = ManufacturingActivityEvidence.CleanText(step.Label) }); }
        catch { return null; }
    }
}
