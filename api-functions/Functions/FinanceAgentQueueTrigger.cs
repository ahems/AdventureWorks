using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Core;
using Azure.Identity;
using Microsoft.ApplicationInsights;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// Queue-triggered processor for finance-agent-queue: invokes the hosted AI Finance Manager
/// (FINANCE_AGENT_ENDPOINT) for one review, records its findings and turns its recommendedActions into
/// validated proposals. Mirrors <see cref="ManufacturingAgentQueueTrigger"/>, including the shared
/// <see cref="ModelCapacityBackoff"/> for model throttling (which never consumes failure retries)
/// and exponential backoff (10 s × 2^n, 8 attempts) for other transient failures.
/// </summary>
public class FinanceAgentQueueTrigger
{
    internal const string QueueName = FinanceAgentRunService.QueueName;
    internal const string AgentName = "finance-agent";
    internal const string AgentLabel = "finance agent";
    internal const string Group = "finance-agent";
    private  const int    MaxRetries = 8;
    internal const int    MaxThrottleAttempts = ManufacturingAgentQueueTrigger.MaxThrottleAttempts;
    internal const int    MaxRootCauses = 10;
    internal const int    MaxActions = 20;
    private  const int    MaxDetailLength = 1000;
    private  const string ModelCapacityReason = "Waiting for model capacity (rate limited; shared backoff).";

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly Regex Identifier = new(@"\A[A-Za-z0-9_.-]{1,160}\z", RegexOptions.CultureInvariant);

    private readonly ILogger<FinanceAgentQueueTrigger> _logger;
    private readonly FinanceAgentConfigService _configService;
    private readonly FinanceAgentRunService _runService;
    private readonly FinanceProposalService _proposalService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TokenCredential _credential;
    private readonly WebPubSubService _webPubSub;
    private readonly DecisionService _decisions;
    private readonly TelemetryClient? _telemetry;
    private readonly AgentHandoffFlows? _handoffs;
    private readonly string _agentEndpoint;
    private readonly string _projectEndpoint;
    private readonly string _functionsBaseUrl;

    public FinanceAgentQueueTrigger(
        ILogger<FinanceAgentQueueTrigger> logger,
        FinanceAgentConfigService configService,
        FinanceAgentRunService runService,
        FinanceProposalService proposalService,
        IHttpClientFactory httpClientFactory,
        DefaultAzureCredential credential,
        WebPubSubService webPubSub,
        DecisionService decisions,
        IConfiguration configuration,
        TelemetryClient? telemetry = null,
        AgentHandoffFlows? handoffs = null)
    {
        _logger            = logger;
        _configService     = configService;
        _runService        = runService;
        _proposalService   = proposalService;
        _httpClientFactory = httpClientFactory;
        _credential        = credential;
        _webPubSub         = webPubSub;
        _decisions         = decisions;
        _telemetry         = telemetry;
        _handoffs          = handoffs;
        _agentEndpoint     = configuration["FINANCE_AGENT_ENDPOINT"] ?? string.Empty;
        _projectEndpoint   = configuration["AI_FOUNDRY_PROJECT_ENDPOINT"] ?? string.Empty;
        _functionsBaseUrl  = (configuration["API_FUNCTIONS_URL"] ?? string.Empty).TrimEnd('/');
    }

    [Function(nameof(FinanceAgentQueue_QueueTrigger))]
    public async Task FinanceAgentQueue_QueueTrigger(
        [QueueTrigger(QueueName, Connection = "AzureWebJobsStorage")] BinaryData queueMessage)
    {
        using var attempt = BackgroundWorkTelemetry.Begin("finance-agent", queueMessage.ToString());
        FinanceAgentQueueMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<FinanceAgentQueueMessage>(queueMessage.ToString(), JsonOpts);
        }
        catch (Exception ex)
        {
            attempt.SetOutcome("rejected");
            _logger.LogError(ex, "[FinanceAgentQueue] Failed to deserialise message — dropping.");
            return;
        }
        if (msg == null || !Guid.TryParse(msg.RunId, out _) || !IsKnownTrigger(msg.Trigger))
        {
            attempt.SetOutcome("rejected");
            _logger.LogWarning("[FinanceAgentQueue] Null or invalid message — discarding.");
            return;
        }
        attempt.Tag("run.id", msg.RunId);
        attempt.Tag("job.id", msg.RunId);

        if (string.IsNullOrEmpty(_agentEndpoint))
        {
            attempt.SetOutcome("skipped");
            _logger.LogWarning("[FinanceAgentQueue] FINANCE_AGENT_ENDPOINT is not configured. Skipping RunId={RunId}.", msg.RunId);
            return;
        }

        var mode = await _configService.GetModeAsync();
        if (msg.HandoffId is not null && mode != FinanceAgentMode.Off)
        {
            var queuedRun = await _runService.GetRunAsync(msg.RunId);
            mode = queuedRun?.Mode == (int)FinanceAgentMode.ReadOnly ? FinanceAgentMode.ReadOnly : HandoffMode(mode);
        }
        if (mode == FinanceAgentMode.Off)
        {
            attempt.SetOutcome("skipped");
            _logger.LogInformation("[FinanceAgentQueue] Agent is Off — discarding RunId={RunId}.", msg.RunId);
            await _runService.CompleteRunAsync(msg.RunId,
                "Agent was switched to Off — review skipped without analysis.", null, null, null, null);
            if (msg.HandoffId is { } skippedHandoff && _handoffs is not null)
                await _handoffs.CompleteAsync(skippedHandoff, false, "The AI Finance Manager is Off.");
            return;
        }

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
            _logger.LogWarning("[FinanceAgentQueue] Model backoff state unavailable (HTTP {Status}); proceeding.", ex.Status);
        }

        await _runService.StartRunAsync(msg.RunId);
        await _webPubSub.SendToGroupAsync(Group, new { @event = "run-started", runId = msg.RunId, trigger = msg.Trigger });

        var stepCallback = string.IsNullOrEmpty(_functionsBaseUrl)
            ? null
            : $"{_functionsBaseUrl}/api/finance/agent-runs/{msg.RunId}/step";
        _logger.LogInformation("[FinanceAgentQueue] Invoking hosted agent for RunId={RunId}, Trigger={Trigger}, Mode={Mode}, Attempt={Attempt}",
            msg.RunId, msg.Trigger, mode, msg.RetryCount + 1);

        try
        {
            var json = JsonSerializer.Serialize(new { input = BuildUserMessage(msg, mode, stepCallback), stream = false }, JsonOpts);
            var body = await ManufacturingAgentQueueTrigger.SendHostedRawAsync(_httpClientFactory, _credential,
                _projectEndpoint, _agentEndpoint, AgentName, AgentHttpClients.HostedFinance, json, CancellationToken.None);
            await TryRecordEvidenceAsync(msg.RunId, body);
            var result = ParseFinanceAgentResponse(body);

            List<FinanceProposalEntity> proposals = [];
            if (mode is FinanceAgentMode.ProposePending or FinanceAgentMode.Guided && result.Recommendations.Count > 0)
                proposals = await CreateProposalsAsync(msg.RunId, result.Recommendations);
            if (mode == FinanceAgentMode.Guided && proposals.Count > 0)
                await TriageProposalsAsync(proposals, result.FindingsSummary, msg.RunId);
            if (_handoffs is not null && proposals.Count > 0)
                await _handoffs.AutoSendFinanceProposalsAsync(msg.RunId, msg.HandoffId is not null, proposals);

            var attention = AttentionFor(result.Recommendations, proposals);
            await _runService.CompleteRunAsync(msg.RunId, result.FindingsSummary, result.RootCauses, result.ToolsUsed,
                proposals.Select(p => p.ProposalId).ToList(), result.ActionsExecuted,
                result.ToolEvidenceJson, result.MetricsJson, attention);

            _logger.LogInformation("[FinanceAgentQueue] RunId={RunId} completed.", msg.RunId);
            if (msg.HandoffId is { } completedHandoff && _handoffs is not null)
                await _handoffs.CompleteAsync(completedHandoff, true);
            await _webPubSub.SendToGroupAsync(Group, new
            {
                @event = "run-completed",
                runId = msg.RunId,
                status = "completed",
                proposalCount = proposals.Count,
                needsAttention = attention.Count > 0,
            });
            if (backoffState is { ConsecutiveThrottles: > 0 })
            {
                try { await backoff.RecordSuccessAsync(); }
                catch (RequestFailedException) { /* escalation resets on the next success */ }
            }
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
            _logger.LogWarning("[FinanceAgentQueue] Transient failure for RunId={RunId} (attempt {Attempt}, type {ErrorType}). Will retry.",
                msg.RunId, msg.RetryCount + 1, ex.GetType().Name);
            await HandleRetryAsync(msg, "Unexpected hosted-agent processing failure.");
        }
    }

    internal static bool IsKnownTrigger(string? trigger) => trigger is "manual" or "cash-floor" or "runway" or HrHandoffTrigger;

    /// <summary>A review requested by the AI HR Assistant through an agent hand-off.</summary>
    internal const string HrHandoffTrigger = "hr-handoff";

    /// <summary>Guided runs the hosted agent as ProposePending; Decision triage happens afterwards here.</summary>
    public static FinanceAgentMode HostedAgentMode(FinanceAgentMode mode) =>
        mode == FinanceAgentMode.Guided ? FinanceAgentMode.ProposePending : mode;

    internal static FinanceAgentMode HandoffMode(FinanceAgentMode mode) =>
        mode is FinanceAgentMode.FullyAutonomous or FinanceAgentMode.Guided ? FinanceAgentMode.ProposePending : mode;

    /// <summary>The user message the hosted finance agent expects (invariant-culture decimals).</summary>
    internal static string BuildUserMessage(FinanceAgentQueueMessage msg, FinanceAgentMode mode, string? stepCallbackUrl)
    {
        var agentMode = HostedAgentMode(mode);
        return "Financial review requested.\n" +
            $"Trigger={msg.Trigger}\n" +
            $"CashUsd={FinanceProposalValidator.Usd(msg.CashUsd)}\n" +
            $"CashFloorUsd={FinanceProposalValidator.Usd(msg.CashFloorUsd)}\n" +
            $"Mode={agentMode} ({(int)agentMode})\n" +
            $"RunID={msg.RunId}\n" +
            (stepCallbackUrl != null ? $"StepCallbackUrl={stepCallbackUrl}\n" : "") +
            HandoffContext(msg);
    }

    /// <summary>Hand-off context for hr-handoff runs (one line each; the summary carries no PII).</summary>
    internal static string HandoffContext(FinanceAgentQueueMessage msg)
    {
        if (msg.HandoffId is null) return "";
        var summary = Regex.Replace(msg.HandoffSummary ?? "", @"\s+", " ").Trim();
        return $"HandoffId={msg.HandoffId}\n" +
            "HandoffFrom=hr-agent\n" +
            (summary.Length > 0 ? $"HandoffSummary={summary}\n" : "");
    }

    private async Task TryRecordEvidenceAsync(string runId, string body)
    {
        // Keep the safe projection even when the envelope is rejected; never the raw response.
        try
        {
            using var doc = JsonDocument.Parse(body);
            var evidence = FinanceActivityEvidence.Extract(doc.RootElement);
            await _runService.RecordEvidenceAsync(runId, evidence.Evidence, evidence.Metrics);
        }
        catch (JsonException) { }
    }

    // ── Response parsing ──────────────────────────────────────────────────────

    /// <summary>
    /// Validates the hosted Responses envelope and parses the final findings JSON. Rejections surface
    /// as <see cref="ManufacturingAgentThrottledException"/> (retried) and model throttling as
    /// <see cref="ManufacturingAgentRateLimitedException"/> (shared backoff).
    /// </summary>
    internal static FinanceAgentResult ParseFinanceAgentResponse(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            var agentText = ManufacturingAgentQueueTrigger.ExtractFinalAgentText(root, AgentLabel);
            var evidence = FinanceActivityEvidence.Extract(root);

            JsonDocument innerDoc;
            try
            {
                innerDoc = JsonDocument.Parse(agentText);
            }
            catch (JsonException)
            {
                ManufacturingAgentQueueTrigger.RejectMalformedStructuredText(agentText);
                return new FinanceAgentResult(ManufacturingActivityEvidence.CleanText(agentText), [], [], [], [],
                    evidence.Evidence, evidence.Metrics);
            }

            using (innerDoc)
            {
                var inner = innerDoc.RootElement;
                var summary = ManufacturingAgentQueueTrigger.ValidateFindingsObject(inner, AgentLabel);
                return new FinanceAgentResult(
                    ManufacturingActivityEvidence.CleanText(summary),
                    ParseRootCauses(inner),
                    ParseToolsUsed(inner),
                    ParseActionsExecuted(inner),
                    FinanceProposalValidator.ParseRecommendations(inner),
                    evidence.Evidence, evidence.Metrics);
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

    private static List<FinanceRootCause> ParseRootCauses(JsonElement inner)
    {
        var result = new List<FinanceRootCause>();
        if (!inner.TryGetProperty("rootCauses", out var items) || items.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in items.EnumerateArray())
        {
            if (result.Count == MaxRootCauses) break;
            if (item.ValueKind != JsonValueKind.Object || Text(item, "title", 200) is not { } title) continue;
            decimal? impact = item.TryGetProperty("impactUsd", out var i) && i.ValueKind == JsonValueKind.Number &&
                i.TryGetDecimal(out var value) && Math.Abs(value) <= FinanceProposalValidator.MaxImpactUsd
                ? Math.Round(value, 2) : null;
            result.Add(new FinanceRootCause(title, Text(item, "detail", MaxDetailLength), Text(item, "evidence", MaxDetailLength), impact));
        }
        return result;
    }

    private static List<string> ParseToolsUsed(JsonElement inner)
    {
        if (!inner.TryGetProperty("toolsUsed", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        return items.EnumerateArray()
            .Where(i => i.ValueKind == JsonValueKind.String && Identifier.IsMatch(i.GetString()!))
            .Select(i => i.GetString()!).Distinct(StringComparer.Ordinal).Take(50).ToList();
    }

    private static List<FinanceExecutedAction> ParseActionsExecuted(JsonElement inner)
    {
        var result = new List<FinanceExecutedAction>();
        if (!inner.TryGetProperty("actionsExecuted", out var items) || items.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in items.EnumerateArray())
        {
            if (result.Count == MaxActions) break;
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = Clean(item.GetString(), 400);
                if (text is not null) result.Add(new FinanceExecutedAction(null, null, text));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object || Text(item, "summary", 400) is not { } summary) continue;
            var tool = item.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String &&
                Identifier.IsMatch(t.GetString()!) ? t.GetString() : null;
            string? target = item.TryGetProperty("target", out var g) ? g.ValueKind switch
            {
                JsonValueKind.String => Clean(g.GetString(), 120),
                JsonValueKind.Number => g.GetRawText(),
                _ => null,
            } : null;
            result.Add(new FinanceExecutedAction(tool, target, summary));
        }
        return result;
    }

    private static string? Text(JsonElement item, string name, int max) =>
        item.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? Clean(e.GetString(), max) : null;

    private static string? Clean(string? value, int max)
    {
        if (value is null) return null;
        var text = ManufacturingActivityEvidence.CleanText(value).Trim();
        if (text.Length == 0) return null;
        return text.Length > max ? text[..max] : text;
    }

    /// <summary>Advisory items and other-team handoffs need a person even without a pending decision.</summary>
    internal static List<FinanceAttentionItem> AttentionFor(
        IReadOnlyList<FinanceRecommendation> recommendations, IReadOnlyList<FinanceProposalEntity> proposals)
    {
        if (proposals.Count > 0)
            return proposals.Where(p => !p.Executable || p.Handoff != null)
                .Select(p => new FinanceAttentionItem(p.Title, p.Handoff, p.ProposalId)).ToList();
        return recommendations.Where(r => !r.Executable || r.Handoff != null)
            .Select(r => new FinanceAttentionItem(r.Title, r.Handoff, null)).ToList();
    }

    // ── Proposals ─────────────────────────────────────────────────────────────

    private async Task<List<FinanceProposalEntity>> CreateProposalsAsync(string runId, IReadOnlyList<FinanceRecommendation> recommendations)
    {
        // Created in-process: the queue trigger has no user token, and the model never writes proposals.
        var created = new List<FinanceProposalEntity>();
        foreach (var recommendation in recommendations)
        {
            try
            {
                created.Add(await _proposalService.CreateAsync(runId, recommendation));
            }
            catch (Exception ex)
            {
                BackgroundWorkTelemetry.Outcome("partial");
                _logger.LogError(ex, "[FinanceAgentQueue] Proposal creation failed for run {RunId}", runId);
            }
        }
        if (created.Count > 0)
            await _webPubSub.SendToGroupAsync(Group, new { @event = "proposal-created", runId, count = created.Count });
        return created;
    }

    private async Task TriageProposalsAsync(List<FinanceProposalEntity> proposals, string? findingsSummary, string runId)
    {
        foreach (var proposal in proposals)
        {
            try
            {
                if (proposal.Status != "pending") continue;
                var verdict  = await FinanceProposalGate.EvaluateAsync(_decisions, proposal, findingsSummary);
                var recorded = await _proposalService.RecordDecisionAsync(proposal, verdict);
                if (recorded && verdict.AutoReject)
                    await _webPubSub.SendToGroupAsync(Group, new
                    {
                        @event = "proposal-decided", proposalId = proposal.ProposalId, status = proposal.Status,
                    });
                _telemetry?.TrackEvent("FinanceProposal.Triaged", new Dictionary<string, string>
                {
                    ["proposalId"]     = proposal.ProposalId,
                    ["runId"]          = runId,
                    ["recommendation"] = verdict.Recommendation,
                    ["reason"]         = verdict.Reason,
                    ["recorded"]       = recorded ? "true" : "false",
                });
            }
            catch (Exception ex)
            {
                BackgroundWorkTelemetry.Outcome("partial");
                _logger.LogWarning(ex, "[FinanceAgentQueue] Decision triage failed for proposal {ProposalId}", proposal.ProposalId);
            }
        }
    }

    // ── Backoff and retries ───────────────────────────────────────────────────

    private static TimeSpan WithJitter(TimeSpan delay) =>
        delay + TimeSpan.FromSeconds(Random.Shared.Next(1, (int)Math.Clamp(delay.TotalSeconds, 2, 60)));

    private async Task DeferForModelCapacityAsync(FinanceAgentQueueMessage msg, TimeSpan paused)
    {
        var delay = WithJitter(paused);
        _logger.LogInformation("[FinanceAgentQueue] RunId={RunId} deferred {Delay}s for shared model-capacity backoff.",
            msg.RunId, (int)delay.TotalSeconds);
        await _runService.WaitForModelCapacityAsync(msg.RunId, DateTimeOffset.UtcNow.Add(delay), ModelCapacityReason);
        await _runService.EnqueueAsync(msg, delay);
    }

    private async Task HandleRateLimitAsync(FinanceAgentQueueMessage msg, ModelCapacityBackoff backoff, int? retryAfterSeconds)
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
        _logger.LogWarning("[FinanceAgentQueue] RunId={RunId} model rate limited (throttle {Attempt}/{Max}). Re-enqueuing in {Delay}s.",
            msg.RunId, throttleCount, MaxThrottleAttempts, (int)delay.TotalSeconds);
        await _runService.WaitForModelCapacityAsync(msg.RunId, now.Add(delay), ModelCapacityReason);
        await _runService.EnqueueAsync(msg with { ThrottleCount = throttleCount }, delay);
        BackgroundWorkTelemetry.Outcome("retrying");
    }

    private async Task HandleRetryAsync(FinanceAgentQueueMessage msg, string errorMessage)
    {
        var retryCount = msg.RetryCount + 1;
        if (retryCount > MaxRetries)
        {
            await FailRunAsync(msg, $"Max retries ({MaxRetries}) exceeded. Last error: {errorMessage}");
            return;
        }
        var delay = TimeSpan.FromSeconds((int)Math.Pow(2, retryCount) * 10);
        _logger.LogWarning("[FinanceAgentQueue] RunId={RunId} retry {Attempt}/{Max} in {Delay}s. Error: {Error}",
            msg.RunId, retryCount, MaxRetries, (int)delay.TotalSeconds, errorMessage);
        await _runService.RetryRunAsync(msg.RunId, retryCount, DateTimeOffset.UtcNow.Add(delay), errorMessage);
        await _runService.EnqueueAsync(msg with { RetryCount = retryCount }, delay);
        BackgroundWorkTelemetry.Outcome("retrying");
    }

    private async Task FailRunAsync(FinanceAgentQueueMessage msg, string error)
    {
        BackgroundWorkTelemetry.Outcome("failed");
        _logger.LogError("[FinanceAgentQueue] RunId={RunId} failed: {Error}", msg.RunId, error);
        await _runService.FailRunAsync(msg.RunId, error);
        if (msg.HandoffId is { } failedHandoff && _handoffs is not null)
            await _handoffs.CompleteAsync(failedHandoff, false, "The AI Finance Manager run failed.");
        await _webPubSub.SendToGroupAsync(Group, new { @event = "run-completed", runId = msg.RunId, status = "failed" });
        // Runtime retries still apply; poison transfer is not confirmed here.
        throw new InvalidOperationException($"Max retries exceeded for RunId={msg.RunId}");
    }
}

internal sealed record FinanceAgentResult(
    string FindingsSummary,
    List<FinanceRootCause> RootCauses,
    List<string> ToolsUsed,
    List<FinanceExecutedAction> ActionsExecuted,
    List<FinanceRecommendation> Recommendations,
    string? ToolEvidenceJson = null,
    string? MetricsJson = null);
