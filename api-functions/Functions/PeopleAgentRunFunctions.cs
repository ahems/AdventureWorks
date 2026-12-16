using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ApiFunctions.Auth;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// AI HR Assistant configuration (mirrors <see cref="FinanceAgentConfigFunctions"/>).
/// GET /api/people/agent-config – pure read; PUT /api/people/agent-config – validated partial update.
/// </summary>
public class PeopleAgentConfigFunctions(
    ILogger<PeopleAgentConfigFunctions> logger,
    PeopleAgentConfigService configService)
{
    [Function(nameof(GetPeopleAgentConfig))]
    public async Task<HttpResponseData> GetPeopleAgentConfig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/agent-config")] HttpRequestData req)
        => await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleAgentConfigService.ToDto(await configService.GetConfigAsync()));

    [Function(nameof(PutPeopleAgentConfig))]
    public async Task<HttpResponseData> PutPeopleAgentConfig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "people/agent-config")] HttpRequestData req,
        FunctionContext context)
    {
        PeopleAgentConfigService.ConfigUpdate? update;
        try
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            if (!PeopleAgentConfigService.TryParseUpdate(doc.RootElement, out update, out var error))
                return await FinanceAgentHttp.ErrorAsync(req, error!);
        }
        catch (JsonException)
        {
            return await FinanceAgentHttp.ErrorAsync(req, "Body must be a JSON object.");
        }

        await configService.SaveAsync(update!, FinanceFunctions.ActorFor(FunctionUser.Current(context)));
        var saved = await configService.GetConfigAsync();
        logger.LogInformation("[PeopleAgentConfig] Mode {Mode}, enabled {Enabled}.", saved.Mode, saved.Enabled);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleAgentConfigService.ToDto(saved));
    }
}

/// <summary>
/// AI HR Assistant runs and queue management (mirrors <see cref="FinanceAgentRunFunctions"/>).
///
/// GET    /api/people/agent-runs                 – Recent runs.
/// POST   /api/people/agent-runs                 – Queue a manual or weekly-roster run (202 run).
/// GET    /api/people/agent-runs/{id}            – One run with steps, proposals and hand-offs.
/// POST   /api/people/agent-runs/{id}/step       – Hosted agent progress callback.
/// GET    /api/people/agent-queue-status         – Queue depth, poison depth, drain estimate.
/// DELETE /api/people/agent-queue                – Clear pending messages.
/// DELETE /api/people/agent-queue/poison         – Clear the poison queue.
/// </summary>
public class PeopleAgentRunFunctions(
    ILogger<PeopleAgentRunFunctions> logger,
    PeopleAgentRunService runService,
    PeopleProposalService proposals,
    PeopleAgentTrigger trigger,
    AgentHandoffService handoffs)
{
    private static readonly Regex StepKey = new(@"\A[A-Za-z0-9_.-]{1,160}\z", RegexOptions.CultureInvariant);
    internal const int MaxRuns = 50;

    [Function(nameof(GetPeopleAgentRuns))]
    public async Task<HttpResponseData> GetPeopleAgentRuns(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/agent-runs")] HttpRequestData req)
    {
        var limit = int.TryParse(req.Query["limit"], out var l) ? Math.Clamp(l, 1, MaxRuns) : 20;
        var runs = await runService.ListRecentAsync(limit);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new { items = runs.Select(PeopleAgentRunService.ToDto) });
    }

    [Function(nameof(StartPeopleAgentRun))]
    public async Task<HttpResponseData> StartPeopleAgentRun(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/agent-runs")] HttpRequestData req,
        FunctionContext context)
    {
        StartRunBody? body = null;
        try
        {
            var text = await req.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(text))
                body = JsonSerializer.Deserialize<StartRunBody>(text, FinanceAgentHttp.Json);
        }
        catch (JsonException)
        {
            return await FinanceAgentHttp.ErrorAsync(req, "Body must be JSON: { trigger?, prompt?, from?, to? }.");
        }

        var triggerName = string.IsNullOrWhiteSpace(body?.Trigger) ? PeopleAgentTriggerNames.Manual : body!.Trigger!.Trim();
        if (triggerName is not (PeopleAgentTriggerNames.Manual or PeopleAgentTriggerNames.WeeklyRoster))
            return await FinanceAgentHttp.ErrorAsync(req, "trigger must be 'manual' or 'weekly-roster'.");

        var result = await trigger.QueueAsync(new PeopleRunRequest(triggerName,
            FinanceFunctions.ActorFor(FunctionUser.Current(context)), body?.Prompt, body?.From, body?.To));
        if (!result.Queued)
            return result.Refusal switch
            {
                PeopleAgentTrigger.Invalid => await FinanceAgentHttp.ErrorAsync(req,
                    "from/to must be ISO dates (from ≤ to, at most 31 days apart)."),
                PeopleAgentTrigger.Disabled => await FinanceAgentHttp.ErrorAsync(req,
                    "The AI HR Assistant is disabled.", HttpStatusCode.Conflict),
                PeopleAgentTrigger.TriggerOff => await FinanceAgentHttp.ErrorAsync(req,
                    $"The {triggerName} trigger is switched off.", HttpStatusCode.Conflict),
                PeopleAgentTrigger.Active => await FinanceAgentHttp.ErrorAsync(req,
                    "An HR review is already queued or running.", HttpStatusCode.Conflict),
                _ => await FinanceAgentHttp.ErrorAsync(req,
                    "The daily run budget is used up. Try again tomorrow or raise maxRunsPerDay.", HttpStatusCode.TooManyRequests),
            };

        logger.LogInformation("[PeopleAgentRun] {Trigger} run {RunId} queued.", triggerName, result.RunId);
        var run = await runService.GetRunAsync(result.RunId!);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.Accepted,
            run is null ? new { runId = result.RunId, status = "queued" } : PeopleAgentRunService.ToDto(run));
    }

    [Function(nameof(GetPeopleAgentRun))]
    public async Task<HttpResponseData> GetPeopleAgentRun(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/agent-runs/{id}")] HttpRequestData req,
        FunctionContext context, string id)
    {
        if (!Guid.TryParse(id, out _)) return await FinanceAgentHttp.ErrorAsync(req, "Run ID must be a GUID.");
        var run = await runService.GetRunAsync(id);
        if (run is null) return await FinanceAgentHttp.ErrorAsync(req, $"Run {id} not found.", HttpStatusCode.NotFound);

        var includePay = FunctionUser.Current(context).HasScope(FunctionScopes.PeoplePayRead);
        var runProposals = (await proposals.ListAsync("all")).Where(p => p.RunId == id).OrderBy(p => p.CreatedAt)
            .Select(p => PeopleProposalService.ToDto(p, includePay));
        var runHandoffs = (await handoffs.ListAsync()).Where(h => h.SourceRunId == id || h.TargetRunId == id)
            .Select(AgentHandoffService.ToDto);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK,
            RunDetail(PeopleAgentRunService.ToDto(run), runProposals, runHandoffs));
    }

    /// <summary>The run DTO's fields at the top level, plus its proposals and hand-offs.</summary>
    internal static JsonObject RunDetail(object runDto, IEnumerable<object> runProposals, IEnumerable<object> runHandoffs)
    {
        var detail = JsonSerializer.SerializeToNode(runDto, FinanceAgentHttp.Json)!.AsObject();
        detail["proposals"] = JsonSerializer.SerializeToNode(runProposals.ToList(), FinanceAgentHttp.Json);
        detail["handoffs"] = JsonSerializer.SerializeToNode(runHandoffs.ToList(), FinanceAgentHttp.Json);
        return detail;
    }

    [Function(nameof(PostPeopleAgentStep))]
    public async Task<HttpResponseData> PostPeopleAgentStep(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/agent-runs/{id}/step")] HttpRequestData req,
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
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    [Function(nameof(GetPeopleAgentQueueStatus))]
    public async Task<HttpResponseData> GetPeopleAgentQueueStatus(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/agent-queue-status")] HttpRequestData req)
        => await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, await runService.GetQueueStatusAsync());

    [Function(nameof(ClearPeopleAgentQueue))]
    public async Task<HttpResponseData> ClearPeopleAgentQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "people/agent-queue")] HttpRequestData req)
    {
        await runService.ClearQueueAsync(id => handoffs.CompleteAsync(id, false, "Cancelled: the HR queue was cleared."));
        logger.LogInformation("[PeopleAgentRun] People agent queue cleared via API.");
        await runService.PublishChangedAsync();
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    [Function(nameof(ClearPeopleAgentPoisonQueue))]
    public async Task<HttpResponseData> ClearPeopleAgentPoisonQueue(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "people/agent-queue/poison")] HttpRequestData req)
    {
        await runService.ClearPoisonQueueAsync();
        logger.LogInformation("[PeopleAgentRun] People agent poison queue cleared via API.");
        await runService.PublishChangedAsync();
        return req.CreateResponse(HttpStatusCode.NoContent);
    }

    private sealed record StartRunBody(string? Trigger, string? Prompt, string? From, string? To);
}
