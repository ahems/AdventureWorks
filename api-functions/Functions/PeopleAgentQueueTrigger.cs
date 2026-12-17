using System.Globalization;
using CultureInfo = System.Globalization.CultureInfo;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// Queue-triggered AI HR Assistant run (mirrors <see cref="FinanceAgentQueueTrigger"/>). Invokes the hosted
/// people agent at PEOPLE_AGENT_ENDPOINT, validates its output with <see cref="PeopleProposalValidator"/>,
/// creates proposals in-process (ProposePending / FullyAutonomous) and, in FullyAutonomous only,
/// auto-executes <c>roster_assignment</c> and <c>approve_timecards</c>. Pay never auto-executes.
/// </summary>
public class PeopleAgentQueueTrigger
{
    internal const string QueueName = PeopleAgentRunService.QueueName;
    internal const string AgentName = "people-agent";
    internal const string AgentLabel = "people agent";
    internal const string Group = PeopleAgentRunService.Group;
    internal const string AutoActor = "AI HR Assistant";
    private  const int    MaxRetries = 8;
    internal const int    MaxThrottleAttempts = ManufacturingAgentQueueTrigger.MaxThrottleAttempts;
    private  const string ModelCapacityReason = "Waiting for model capacity (rate limited; shared backoff).";

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ILogger<PeopleAgentQueueTrigger> _logger;
    private readonly PeopleAgentConfigService _configService;
    private readonly PeopleAgentRunService _runService;
    private readonly PeopleProposalService _proposalService;
    private readonly IPeopleAgentActions _actions;
    private readonly AgentHandoffFlows? _handoffs;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TokenCredential _credential;
    private readonly string _agentEndpoint;
    private readonly string _projectEndpoint;
    private readonly string _functionsBaseUrl;

    public PeopleAgentQueueTrigger(
        ILogger<PeopleAgentQueueTrigger> logger,
        PeopleAgentConfigService configService,
        PeopleAgentRunService runService,
        PeopleProposalService proposalService,
        IPeopleAgentActions actions,
        IHttpClientFactory httpClientFactory,
        DefaultAzureCredential credential,
        IConfiguration configuration,
        AgentHandoffFlows? handoffs = null)
    {
        _logger            = logger;
        _configService     = configService;
        _runService        = runService;
        _proposalService   = proposalService;
        _actions           = actions;
        _handoffs          = handoffs;
        _httpClientFactory = httpClientFactory;
        _credential        = credential;
        _agentEndpoint     = configuration["PEOPLE_AGENT_ENDPOINT"] ?? string.Empty;
        _projectEndpoint   = configuration["AI_FOUNDRY_PROJECT_ENDPOINT"] ?? string.Empty;
        _functionsBaseUrl  = (configuration["API_FUNCTIONS_URL"] ?? string.Empty).TrimEnd('/');
    }

    [Function(nameof(PeopleAgentQueue_QueueTrigger))]
    public async Task PeopleAgentQueue_QueueTrigger(
        [QueueTrigger(QueueName, Connection = "AzureWebJobsStorage")] BinaryData queueMessage)
    {
        using var attempt = BackgroundWorkTelemetry.Begin("people-agent", queueMessage.ToString());
        PeopleAgentQueueMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<PeopleAgentQueueMessage>(queueMessage.ToString(), JsonOpts);
        }
        catch (Exception ex)
        {
            attempt.SetOutcome("rejected");
            _logger.LogError(ex, "[PeopleAgentQueue] Failed to deserialise message — dropping.");
            return;
        }
        if (msg == null || !Guid.TryParse(msg.RunId, out _) || !PeopleAgentTriggerNames.IsKnown(msg.Trigger))
        {
            attempt.SetOutcome("rejected");
            _logger.LogWarning("[PeopleAgentQueue] Null or invalid message — discarding.");
            return;
        }
        attempt.Tag("run.id", msg.RunId);
        attempt.Tag("job.id", msg.RunId);

        if (string.IsNullOrEmpty(_agentEndpoint))
        {
            attempt.SetOutcome("failed");
            _logger.LogError("[PeopleAgentQueue] PEOPLE_AGENT_ENDPOINT is not configured. RunId={RunId} cannot start.", msg.RunId);
            await _runService.FailRunAsync(msg.RunId, "The AI HR Assistant endpoint is not configured.");
            if (msg.HandoffId is { } unavailable && _handoffs is not null)
                await _handoffs.CompleteAsync(unavailable, false, "The AI HR Assistant is unavailable.");
            return;
        }

        var existing = await _runService.GetRunAsync(msg.RunId);
        if (existing?.Status is "completed" or "failed")
        {
            attempt.SetOutcome("skipped");
            _logger.LogInformation("[PeopleAgentQueue] RunId={RunId} is already {Status}; skipping.", msg.RunId, existing.Status);
            return;
        }

        var config = await _configService.GetConfigAsync();
        var isHandoff = PeopleAgentTriggerNames.IsHandoff(msg.Trigger);
        if (!config.Enabled || (isHandoff && !config.AllowsHandoff(msg.Trigger, msg.AutomaticHandoff)))
        {
            attempt.SetOutcome("skipped");
            var reason = !config.Enabled ? "The AI HR Assistant is disabled." : "HR is not accepting this type of request.";
            await _runService.SkipRunAsync(msg.RunId, reason);
            if (msg.HandoffId is { } skipped && _handoffs is not null)
                await _handoffs.CompleteAsync(skipped, false, reason);
            return;
        }
        var mode = PeopleAgentTrigger.EffectiveMode(config.Mode, isHandoff);
        if (isHandoff && existing?.Mode == (int)PeopleAgentMode.ReadOnly) mode = PeopleAgentMode.ReadOnly;

        var backoff = _configService.GetModelBackoff();
        ModelCapacityBackoffState? backoffState = null;
        try
        {
            backoffState = await backoff.GetAsync();
            var paused = ModelCapacityBackoff.Remaining(backoffState, DateTimeOffset.UtcNow);
            if (paused > TimeSpan.Zero)
            {
                await DeferForModelCapacityAsync(msg, paused);
                attempt.SetOutcome("retrying");
                return;
            }
        }
        catch (RequestFailedException ex)
        {
            _logger.LogWarning("[PeopleAgentQueue] Model backoff state unavailable (HTTP {Status}); proceeding.", ex.Status);
        }

        await _runService.StartRunAsync(msg.RunId, mode);

        var stepCallback = string.IsNullOrEmpty(_functionsBaseUrl)
            ? null
            : $"{_functionsBaseUrl}/api/people/agent-runs/{msg.RunId}/step";
        _logger.LogInformation("[PeopleAgentQueue] Invoking hosted agent for RunId={RunId}, Trigger={Trigger}, Mode={Mode}, Attempt={Attempt}",
            msg.RunId, msg.Trigger, mode, msg.RetryCount + 1);

        try
        {
            IReadOnlyList<string> gaps = [];
            if (msg.Trigger is PeopleAgentTriggerNames.CoverageGap or PeopleAgentTriggerNames.WeeklyRoster or
                PeopleAgentTriggerNames.ManufacturingHandoff)
                gaps = await TryDescribeGapsAsync(msg);

            var json = JsonSerializer.Serialize(new { input = BuildUserMessage(msg, mode, stepCallback, gaps), stream = false }, JsonOpts);
            var body = await ManufacturingAgentQueueTrigger.SendHostedRawAsync(_httpClientFactory, _credential,
                _projectEndpoint, _agentEndpoint, AgentName, AgentHttpClients.HostedPeople, json, CancellationToken.None);
            await TryRecordEvidenceAsync(msg.RunId, body);
            var result = await ParseAndValidateAsync(body, mode, msg.RunId);

            var proposals = new List<PeopleProposalEntity>();
            var recommendations = msg.Trigger == PeopleAgentTriggerNames.ManufacturingHandoff
                ? result.Proposals.Where(p => p.Kind is PeopleProposalEntity.RosterAssignment or PeopleProposalEntity.Advisory).ToList()
                : result.Proposals;
            if (mode != PeopleAgentMode.ReadOnly && recommendations.Count > 0)
                proposals = await CreateProposalsAsync(msg.RunId, recommendations, config.CostHandoffThresholdUsd);
            if (mode == PeopleAgentMode.FullyAutonomous)
                await AutoExecuteAsync(msg.RunId, mode, proposals);

            await _runService.CompleteRunAsync(msg.RunId, result, proposals.Select(p => p.ProposalId).ToList());
            if (msg.HandoffId is { } handoffId && _handoffs is not null)
                await _handoffs.CompleteAsync(handoffId, true);

            _logger.LogInformation("[PeopleAgentQueue] RunId={RunId} completed with {Count} proposal(s).", msg.RunId, proposals.Count);
            if (backoffState is { ConsecutiveThrottles: > 0 })
            {
                try { await backoff.RecordSuccessAsync(); }
                catch (RequestFailedException) { /* escalation resets on the next success */ }
            }
            await _runService.PublishChangedAsync();
            attempt.Complete();
        }
        catch (ManufacturingAgentRateLimitedException ex)
        {
            await HandleRateLimitAsync(msg, backoff, ex.RetryAfterSeconds);
        }
        catch (ManufacturingAgentThrottledException ex)
        {
            await HandleRetryAsync(msg, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PeopleAgentQueue] Transient failure for RunId={RunId} (attempt {Attempt}, type {ErrorType}). Will retry.",
                msg.RunId, msg.RetryCount + 1, ex.GetType().Name);
            await HandleRetryAsync(msg, "Unexpected hosted-agent processing failure.");
        }
    }

    // ── Agent message ─────────────────────────────────────────────────────────

    /// <summary>
    /// The user message the hosted people agent expects: exactly one <c>Mode=… (n)</c> line plus trigger
    /// context. It carries IDs, dates and counts only — never names, pay or protected attributes.
    /// </summary>
    internal static string BuildUserMessage(PeopleAgentQueueMessage msg, PeopleAgentMode mode, string? stepCallbackUrl,
        IReadOnlyList<string>? coverageGaps = null)
    {
        var sb = new StringBuilder("HR review requested.\n");
        sb.Append("Trigger=").Append(msg.Trigger).Append('\n');
        sb.Append("Mode=").Append(mode).Append(" (").Append((int)mode).Append(")\n");
        sb.Append("RunID=").Append(msg.RunId).Append('\n');
        if (msg.From is not null) sb.Append("From=").Append(msg.From).Append('\n');
        if (msg.To is not null) sb.Append("To=").Append(msg.To).Append('\n');
        if (msg.LocationId is { } location) sb.Append("LocationId=").Append(location.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (OneLine(msg.Reason) is { } reason) sb.Append("Reason=").Append(reason).Append('\n');
        if (OneLine(msg.Prompt) is { } prompt) sb.Append("Prompt=").Append(prompt).Append('\n');
        if (coverageGaps is { Count: > 0 })
        {
            sb.Append("CoverageGaps:\n");
            foreach (var gap in coverageGaps) sb.Append("- ").Append(OneLine(gap)).Append('\n');
        }
        if (msg.HandoffId is not null)
        {
            sb.Append("HandoffId=").Append(msg.HandoffId).Append('\n');
            sb.Append("HandoffFrom=finance-agent\n");
            if (OneLine(msg.HandoffSummary) is { } summary) sb.Append("HandoffSummary=").Append(summary).Append('\n');
        }
        if (stepCallbackUrl is not null) sb.Append("StepCallbackUrl=").Append(stepCallbackUrl).Append('\n');
        return sb.ToString();
    }

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // Newlines and "Mode=" would let free text add a second mode line; flatten and neutralise them.
        var flat = Regex.Replace(ManufacturingActivityEvidence.CleanText(text), @"\s+", " ").Trim();
        flat = Regex.Replace(flat, @"(?i)\bmode\s*=", "mode:");
        return flat.Length == 0 ? null : flat;
    }

    private async Task<IReadOnlyList<string>> TryDescribeGapsAsync(PeopleAgentQueueMessage msg)
    {
        try
        {
            return await _actions.DescribeCoverageGapsAsync(msg.From, msg.To, msg.LocationId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[PeopleAgentQueue] Coverage gaps unavailable for RunId={RunId} ({ErrorType}).", msg.RunId, ex.GetType().Name);
            return [];
        }
    }

    private async Task TryRecordEvidenceAsync(string runId, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var evidence = PeopleActivityEvidence.Extract(doc.RootElement);
            await _runService.RecordEvidenceAsync(runId, evidence.Evidence, evidence.Metrics);
        }
        catch (JsonException) { }
    }

    // ── Response parsing ──────────────────────────────────────────────────────

    /// <summary>Extracts the final findings object from the hosted Responses envelope (rejections are retried).</summary>
    internal static string ExtractFindingsJson(string responseBody, out string evidence, out string metrics)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            var agentText = ManufacturingAgentQueueTrigger.ExtractFinalAgentText(root, AgentLabel);
            (evidence, metrics) = PeopleActivityEvidence.Extract(root);
            JsonDocument inner;
            try
            {
                inner = JsonDocument.Parse(agentText);
            }
            catch (JsonException)
            {
                ManufacturingAgentQueueTrigger.RejectMalformedStructuredText(agentText);
                return JsonSerializer.Serialize(new { summary = ManufacturingActivityEvidence.CleanText(agentText) });
            }
            using (inner)
            {
                ValidateFindingsObject(inner.RootElement);
                return inner.RootElement.GetRawText();
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new ManufacturingAgentThrottledException($"Hosted agent response rejected: {ex.Message}");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
        {
            throw new ManufacturingAgentThrottledException("Hosted agent response rejected: invalid response.");
        }
    }

    internal static void ValidateFindingsObject(JsonElement inner)
    {
        if (inner.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"{AgentLabel} findings must be a JSON object.");
        // The prompt reports tool failures as {"error":{"code":"tool_failure"}}; surface the code, not "envelope".
        ManufacturingAgentQueueTrigger.RejectResponseError(inner, AgentLabel);
        foreach (var name in new[] { "object", "output", "status" })
            if (inner.TryGetProperty(name, out _))
                throw new InvalidOperationException($"{AgentLabel} findings contain a response envelope.");
        if (!inner.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(summary.GetString()))
            throw new InvalidOperationException($"{AgentLabel} findings require a summary.");
    }

    private async Task<PeopleAgentResult> ParseAndValidateAsync(string body, PeopleAgentMode mode, string runId)
    {
        var findings = ExtractFindingsJson(body, out var evidence, out var metrics);
        using var doc = JsonDocument.Parse(findings);
        var inner = doc.RootElement;
        var context = await BuildContextAsync(inner, mode, runId);
        return PeopleProposalValidator.Validate(inner, mode, context) with { ToolEvidenceJson = evidence, MetricsJson = metrics };
    }

    /// <summary>Looks up the IDs the response cites so the validator can reject unknown or foreign IDs.</summary>
    private async Task<PeopleValidationContext> BuildContextAsync(JsonElement inner, PeopleAgentMode mode, string runId)
    {
        if (mode == PeopleAgentMode.ReadOnly) return PeopleValidationContext.Empty;
        var (roster, timecards, requests) = PeopleProposalValidator.CitedIds(inner);
        var ct = CancellationToken.None;
        return new PeopleValidationContext(
            roster.Count > 0 ? await _actions.GetRunDraftRosterIdsAsync(runId, ct) : new HashSet<long>(),
            timecards.Count > 0 ? await _actions.FindCleanTimecardIdsAsync(timecards, ct) : new HashSet<long>(),
            requests.Count > 0 ? await _actions.FindPendingTimeOffIdsAsync(requests, ct) : new HashSet<int>());
    }

    // ── Proposals and auto-execution ──────────────────────────────────────────

    /// <summary>Proposals above the cost threshold suggest a Finance hand-off (sent only by a person).</summary>
    internal static PeopleRecommendation WithCostHandoff(PeopleRecommendation r, decimal thresholdUsd) =>
        r.Handoff is null && thresholdUsd > 0 && Math.Abs(r.EstimatedCostImpactUsd) >= thresholdUsd
            ? r with { Handoff = AgentHandoffEntity.FinanceAgent }
            : r;

    private async Task<List<PeopleProposalEntity>> CreateProposalsAsync(string runId,
        IReadOnlyList<PeopleRecommendation> recommendations, decimal costThresholdUsd)
    {
        // Created in-process: the queue trigger has no user token, and the model never writes proposals.
        var created = new List<PeopleProposalEntity>();
        foreach (var recommendation in recommendations)
        {
            try
            {
                created.Add(await _proposalService.CreateAsync(runId, WithCostHandoff(recommendation, costThresholdUsd)));
            }
            catch (Exception ex)
            {
                BackgroundWorkTelemetry.Outcome("partial");
                _logger.LogError(ex, "[PeopleAgentQueue] Proposal creation failed for run {RunId}", runId);
            }
        }
        return created;
    }

    private async Task AutoExecuteAsync(string runId, PeopleAgentMode mode, List<PeopleProposalEntity> proposals)
    {
        foreach (var proposal in proposals.Where(p => p.Executable && PeopleProposalValidator.CanAutoExecute(mode, p.Kind)))
        {
            try
            {
                var outcome = await PeopleProposalExecutor.ExecuteAsync(_actions, proposal, AutoActor, CancellationToken.None);
                await _proposalService.DecideAsync(proposal, "executed", AutoActor, outcome, autoExecuted: true);
            }
            catch (PeopleAgentActionException ex)
            {
                BackgroundWorkTelemetry.Outcome("partial");
                await _proposalService.DecideAsync(proposal, "failed", AutoActor, ex.Message, autoExecuted: true);
            }
            catch (Exception ex)
            {
                // Leave it pending for a person; the run itself still completes.
                BackgroundWorkTelemetry.Outcome("partial");
                _logger.LogWarning(ex, "[PeopleAgentQueue] Auto-execution failed for proposal {ProposalId} in run {RunId}",
                    proposal.ProposalId, runId);
            }
        }
    }

    // ── Backoff and retries ───────────────────────────────────────────────────

    private static TimeSpan WithJitter(TimeSpan delay) =>
        delay + TimeSpan.FromSeconds(Random.Shared.Next(1, (int)Math.Clamp(delay.TotalSeconds, 2, 60)));

    private async Task DeferForModelCapacityAsync(PeopleAgentQueueMessage msg, TimeSpan paused)
    {
        var delay = WithJitter(paused);
        _logger.LogInformation("[PeopleAgentQueue] RunId={RunId} deferred {Delay}s for shared model-capacity backoff.",
            msg.RunId, (int)delay.TotalSeconds);
        await _runService.WaitForModelCapacityAsync(msg.RunId, DateTimeOffset.UtcNow.Add(delay), ModelCapacityReason);
        await _runService.EnqueueAsync(msg, delay);
    }

    private async Task HandleRateLimitAsync(PeopleAgentQueueMessage msg, ModelCapacityBackoff backoff, int? retryAfterSeconds)
    {
        var throttleCount = msg.ThrottleCount + 1;
        if (throttleCount > MaxThrottleAttempts)
        {
            await FailRunAsync(msg, $"Model capacity unavailable after {MaxThrottleAttempts} rate-limited attempts.");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        TimeSpan paused;
        try
        {
            var state = await backoff.RecordThrottleAsync(retryAfterSeconds);
            paused = ModelCapacityBackoff.Remaining(state, now);
        }
        catch (Exception ex) when (ex is RequestFailedException or InvalidOperationException)
        {
            paused = ModelCapacityBackoff.PauseFor(throttleCount, retryAfterSeconds);
        }
        if (paused <= TimeSpan.Zero) paused = ModelCapacityBackoff.MinPause;

        var delay = WithJitter(paused);
        _logger.LogWarning("[PeopleAgentQueue] RunId={RunId} model rate limited (throttle {Attempt}/{Max}). Re-enqueuing in {Delay}s.",
            msg.RunId, throttleCount, MaxThrottleAttempts, (int)delay.TotalSeconds);
        await _runService.WaitForModelCapacityAsync(msg.RunId, now.Add(delay), ModelCapacityReason);
        await _runService.EnqueueAsync(msg with { ThrottleCount = throttleCount }, delay);
        BackgroundWorkTelemetry.Outcome("retrying");
    }

    private async Task HandleRetryAsync(PeopleAgentQueueMessage msg, string errorMessage)
    {
        var retryCount = msg.RetryCount + 1;
        if (retryCount > MaxRetries)
        {
            await FailRunAsync(msg, $"Max retries ({MaxRetries}) exceeded. Last error: {errorMessage}");
            return;
        }

        var delay = WithJitter(TimeSpan.FromSeconds(Math.Pow(2, retryCount) * 10));
        _logger.LogWarning("[PeopleAgentQueue] RunId={RunId} retry {Retry}/{Max} in {Delay}s: {Error}",
            msg.RunId, retryCount, MaxRetries, (int)delay.TotalSeconds, errorMessage);
        await _runService.RetryRunAsync(msg.RunId, retryCount, DateTimeOffset.UtcNow.Add(delay), errorMessage);
        await _runService.EnqueueAsync(msg with { RetryCount = retryCount }, delay);
        BackgroundWorkTelemetry.Outcome("retrying");
    }

    private async Task FailRunAsync(PeopleAgentQueueMessage msg, string error)
    {
        BackgroundWorkTelemetry.Outcome("failed");
        _logger.LogError("[PeopleAgentQueue] RunId={RunId} failed: {Error}", msg.RunId, error);
        await _runService.FailRunAsync(msg.RunId, error);
        if (msg.HandoffId is { } handoffId && _handoffs is not null)
            await _handoffs.CompleteAsync(handoffId, false, "The AI HR Assistant run failed.");
        // Runtime retries still apply; poison transfer is not confirmed here.
        throw new InvalidOperationException($"Max retries exceeded for RunId={msg.RunId}");
    }
}

/// <summary>Executes an approved (or FullyAutonomous auto-executed) HR proposal through the HR domain services.</summary>
public static class PeopleProposalExecutor
{
    /// <summary>Kinds that are acknowledged only: a person acts on them outside the assistant.</summary>
    public static bool IsAcknowledgeOnly(string kind) => !PeopleProposalValidator.ExecutableKinds.Contains(kind);

    /// <summary>Performs the proposal's action and returns the outcome text. Throws <see cref="PeopleAgentActionException"/>.</summary>
    public static async Task<string> ExecuteAsync(IPeopleAgentActions actions, PeopleProposalEntity p, string actor, CancellationToken ct)
    {
        switch (p.Kind)
        {
            case PeopleProposalEntity.RosterAssignment:
            {
                var ids = PeopleProposalService.Ids<long>(p.RosterIdsJson);
                if (ids.Count == 0 || p.RunId is null) throw new PeopleAgentActionException("The proposal has no roster drafts.");
                var published = await actions.PublishRunDraftsAsync(p.RunId, ids, actor, ct);
                return $"Published {published} roster assignment(s).";
            }
            case PeopleProposalEntity.ApproveTimecards:
            {
                var ids = PeopleProposalService.Ids<long>(p.TimecardIdsJson);
                if (ids.Count == 0) throw new PeopleAgentActionException("The proposal has no timecards.");
                var approved = await actions.ApproveTimecardsAsync(ids, actor, ct);
                return $"Approved {approved} exception-free timecard(s).";
            }
            case PeopleProposalEntity.TimeOffDecision:
            {
                if (p.RequestId is not { } requestId) throw new PeopleAgentActionException("The proposal has no time-off request.");
                // A person approving a proposal without an explicit decision approves the request.
                var approve = p.Decision != "reject";
                await actions.DecideTimeOffAsync(requestId, approve, $"AI HR Assistant proposal {p.ProposalId}", actor, ct);
                return approve ? "Time-off request approved." : "Time-off request rejected.";
            }
            case PeopleProposalEntity.PayAdjustment:
            {
                if (p.BusinessEntityId is not { } beid || p.ProposedRate is not { } rate || rate <= 0)
                    throw new PeopleAgentActionException("The proposal has no valid pay rate.");
                await actions.ApplyPayChangeAsync(beid, Math.Round((decimal)rate, 4), Truncate(p.Title, 200), p.ProposalId, actor, ct);
                return "Pay change recorded.";
            }
            default:
                throw new PeopleAgentActionException("This proposal is acknowledged, not executed.", conflict: false);
        }
    }

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] : text;
}
