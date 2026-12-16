using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// AI Finance Manager run activity, manual reviews and queue management (mirrors
/// <see cref="ManufacturingAgentRunFunctions"/>).
///
/// GET    /api/finance/agent-runs                 – Recent runs, history pages (history=true) or a cost summary (summary=true).
/// POST   /api/finance/agent-runs                 – Queue a manual "Run financial review" (202 {runId}).
/// POST   /api/finance/agent-runs/{id}/step       – Hosted agent progress callback.
/// GET    /api/finance/agent-queue-status         – Queue depth, poison depth, drain estimate.
/// DELETE /api/finance/agent-queue                – Clear pending messages.
/// DELETE /api/finance/agent-queue/poison         – Clear the poison queue.
/// </summary>
public class FinanceAgentRunFunctions(
    ILogger<FinanceAgentRunFunctions> logger,
    FinanceAgentRunService runService,
    FinanceAgentConfigService configService,
    FinanceProposalService proposals,
    IFinanceAgentTrigger trigger,
    WebPubSubService webPubSub,
    ModelPricingService? pricing = null,
    IConfiguration? configuration = null)
{
    private static readonly Regex Cursor = new(@"\A\d{20}-[0-9a-fA-F-]{36}\z", RegexOptions.CultureInvariant);
    private static readonly Regex StepKey = new(@"\A[A-Za-z0-9_.-]{1,160}\z", RegexOptions.CultureInvariant);

    // The hosted agent runs on the chat deployment.
    private readonly string? _agentDeployment = configuration?["chatGptDeploymentName"];

    [Function(nameof(GetFinanceAgentRuns))]
    public async Task<HttpResponseData> GetFinanceAgentRuns(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/agent-runs")] HttpRequestData req)
    {
        var limit = int.TryParse(req.Query["limit"], out var l) ? Math.Clamp(l, 1, 100) : 20;
        var history = string.Equals(req.Query["history"], "true", StringComparison.OrdinalIgnoreCase);
        FinanceActivityPage? page = null;
        if (history)
        {
            var status = req.Query["status"];
            var before = req.Query["cursor"] ?? req.Query["before"];
            if ((!string.IsNullOrEmpty(status) && status is not ("pending" or "running" or "retrying" or "completed" or "failed" or FinanceAgentRunService.AttentionStatus)) ||
                (before != null && !Cursor.IsMatch(before)) ||
                !TryDate(req.Query["from"], out var from) || !TryDate(req.Query["to"], out var to) ||
                (from.HasValue && to.HasValue && from >= to) || (req.Query["search"]?.Length ?? 0) > 200)
                return req.CreateResponse(HttpStatusCode.BadRequest);
            if (string.Equals(req.Query["summary"], "true", StringComparison.OrdinalIgnoreCase))
            {
                if (before != null || to.HasValue || !string.IsNullOrEmpty(req.Query["search"]))
                    return req.CreateResponse(HttpStatusCode.BadRequest);
                var usage = await runService.ListHistoryUsageAsync(status, from);
                decimal total = 0;
                var priced = 0;
                foreach (var run in usage)
                    if (await EstimateCostAsync(run) is { } cost) { total += cost.EstimatedUsd; priced++; }
                return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK,
                    new { RunCount = usage.Count, PricedRunCount = priced, EstimatedUsd = total });
            }
            page = await runService.ListHistoryAsync(limit, before, status, from, to, req.Query["search"]);
        }

        var runs = page?.Items ?? await runService.ListRecentAsync(limit);
        var costs = new Dictionary<string, ModelCostEstimate?>();
        foreach (var run in runs)
            costs[run.RunId] = await EstimateCostAsync(run.InputTokens.HasValue || run.OutputTokens.HasValue
                ? new(run.Model, run.InputTokens, run.OutputTokens, run.CachedTokens)
                : ManufacturingAgentRunService.ReadUsage(run.MetricsJson));
        var proposalsByRun = await LoadProposalsAsync(runs);

        object ToDto(FinanceAgentRunEntity r) => new
        {
            r.RunId,
            r.Trigger,
            r.SourceHandoffId,
            r.Status,
            r.Mode,
            ModeLabel       = ((FinanceAgentMode)r.Mode).ToString(),
            CashUsd         = Money(r.CashUsd),
            CashFloorUsd    = Money(r.CashFloorUsd),
            r.EnqueuedAt,
            r.StartedAt,
            r.CompletedAt,
            FindingsSummary = SafeText(r.FindingsSummary),
            RootCauses      = Detail(r.RootCausesJson),
            ToolsUsed       = Deserialize<string[]>(r.ToolsUsed),
            ActionsExecuted = Detail(r.ActionsExecuted),
            Proposals       = proposalsByRun.GetValueOrDefault(r.RunId)?.OrderBy(p => p.CreatedAt).Select(FinanceProposalService.ToDto),
            Steps           = FinanceAgentRunService.ParseSteps(r.StepsJson)
                .Select(step => step with { Label = ManufacturingActivityEvidence.CleanText(step.Label) }),
            ToolEvidence    = Detail(r.ToolEvidenceJson),
            Metrics         = Detail(r.MetricsJson),
            EstimatedCost   = costs.GetValueOrDefault(r.RunId),
            Attention       = Detail(r.AttentionJson),
            r.NeedsAttention,
            r.RetryCount,
            r.RetryAfterUtc,
            r.WaitingForModelCapacity,
            Error           = SafeText(r.LastError),
        };

        return history
            ? await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new { Items = runs.Select(ToDto), page!.NextCursor })
            : await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, runs.Select(ToDto));
    }

    [Function(nameof(StartFinanceAgentRun))]
    public async Task<HttpResponseData> StartFinanceAgentRun(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/agent-runs")] HttpRequestData req)
    {
        var config = await configService.GetConfigAsync();
        if (config.Mode == FinanceAgentMode.Off)
            return await FinanceAgentHttp.ErrorAsync(req, "The AI Finance Manager is Off. Choose a mode before running a review.", HttpStatusCode.Conflict);
        if (await runService.HasActiveRunAsync())
            return await FinanceAgentHttp.ErrorAsync(req, "A financial review is already pending or running.", HttpStatusCode.Conflict);

        var runId = await trigger.QueueManualReviewAsync(config);
        logger.LogInformation("[FinanceAgentRun] Manual review {RunId} queued.", runId);
        await webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new { @event = "run-queued", runId, trigger = "manual" });
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.Accepted, new { runId });
    }

    [Function(nameof(PostFinanceAgentStep))]
    public async Task<HttpResponseData> PostFinanceAgentStep(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/agent-runs/{id}/step")] HttpRequestData req,
        string id)
    {
        if (!Guid.TryParse(id, out _)) return req.CreateResponse(HttpStatusCode.BadRequest);
        ManufacturingAgentStepUpdate? update;
        try { update = await JsonSerializer.DeserializeAsync<ManufacturingAgentStepUpdate>(req.Body, FinanceAgentHttp.Json); }
        catch (JsonException) { return req.CreateResponse(HttpStatusCode.BadRequest); }

        if (update == null || string.IsNullOrEmpty(update.Key) || !StepKey.IsMatch(update.Key) ||
            update.Status is not ("started" or "completed") ||
            (update.Status == "started" && string.IsNullOrEmpty(update.Label)))
            return req.CreateResponse(HttpStatusCode.BadRequest);

        if (update.Status == "started")
            await runService.AddStepAsync(id, update.Key, update.Label);
        else
            await runService.CompleteStepAsync(id, update.Key);

        await webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new
        {
            @event = "step-updated",
            runId  = id,
            key    = update.Key,
            status = update.Status,
        });
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    [Function(nameof(GetFinanceAgentQueueStatus))]
    public async Task<HttpResponseData> GetFinanceAgentQueueStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/agent-queue-status")] HttpRequestData req)
        => await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, await runService.GetQueueStatusAsync());

    [Function(nameof(ClearFinanceAgentQueue))]
    public async Task<HttpResponseData> ClearFinanceAgentQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "finance/agent-queue")] HttpRequestData req)
    {
        await runService.ClearQueueAsync();
        logger.LogInformation("[FinanceAgentRun] Finance agent queue cleared via API.");
        await webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new { @event = "queue-cleared" });
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    [Function(nameof(ClearFinanceAgentPoisonQueue))]
    public async Task<HttpResponseData> ClearFinanceAgentPoisonQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "finance/agent-queue/poison")] HttpRequestData req)
    {
        await runService.ClearPoisonQueueAsync();
        logger.LogInformation("[FinanceAgentRun] Finance agent poison queue cleared via API.");
        await webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new { @event = "poison-queue-cleared" });
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    private async Task<Dictionary<string, List<FinanceProposalEntity>>> LoadProposalsAsync(
        IReadOnlyCollection<FinanceAgentRunEntity> runs)
    {
        var withProposals = runs.Where(r => !string.IsNullOrEmpty(r.ProposalIds) && r.ProposalIds != "[]")
            .Select(r => (r.RunId, r.StartedAt ?? r.EnqueuedAt, r.CompletedAt ?? DateTimeOffset.UtcNow))
            .ToList();
        if (withProposals.Count == 0) return new();
        try { return await proposals.ListForRunsAsync(withProposals); }
        catch (Azure.RequestFailedException ex)
        {
            // Proposals are supplementary; the activity itself must still load.
            logger.LogWarning("[FinanceAgentRun] Proposal outcomes unavailable (HTTP {Status}).", ex.Status);
            return new();
        }
    }

    private async Task<ModelCostEstimate?> EstimateCostAsync(ManufacturingRunUsage usage)
    {
        if (pricing is null || (usage.InputTokens is null && usage.OutputTokens is null)) return null;
        return await pricing.EstimateAsync(usage.Model ?? _agentDeployment,
            usage.InputTokens, usage.OutputTokens, usage.CachedTokens);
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

    private static decimal? Money(double? value) => value is { } v ? Math.Round((decimal)v, 2) : null;

    private static string? SafeText(string? text) => text == null ? null : ManufacturingActivityEvidence.CleanText(text);

    private static JsonElement? Detail(string? json) => Deserialize<JsonElement?>(json);

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrEmpty(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return default; }
    }
}
