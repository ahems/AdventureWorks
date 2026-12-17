using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>A request to queue one AI HR Assistant run. Carries no PII.</summary>
public sealed record PeopleRunRequest(
    string Trigger,
    string? RequestedBy = null,
    string? Prompt = null,
    string? From = null,
    string? To = null,
    int? LocationId = null,
    string? Reason = null,
    string? SourceHandoffId = null,
    string? HandoffSummary = null,
    bool AutomaticHandoff = true);

/// <summary>Outcome of a queue attempt: a run ID, or the reason it was refused.</summary>
public sealed record PeopleRunQueueResult(string? RunId, string? Refusal)
{
    public bool Queued => RunId is not null;
}

/// <summary>
/// The real <see cref="IPeopleAgentEnqueuer"/>: queues AI HR Assistant runs on people-agent-queue while
/// honouring the configuration (enabled, per-trigger switches, acceptFinanceHandoffs), the
/// <c>maxRunsPerDay</c> budget and the per-location coverage cool-down. Event-driven callers
/// (timekeeping timer, coverage detection, finance hand-offs) never see exceptions for expected skips.
/// </summary>
public class PeopleAgentTrigger(
    PeopleAgentConfigService config,
    PeopleAgentRunService runs,
    ILogger<PeopleAgentTrigger> logger) : IPeopleAgentEnqueuer
{
    public const string Disabled = "disabled";
    public const string TriggerOff = "trigger-off";
    public const string Active = "active";
    public const string Cooldown = "cooldown";
    public const string Budget = "budget";
    public const string Invalid = "invalid";

    public const int MaxPromptLength = 1000;
    public const int MaxReasonLength = 300;
    public const int MaxWindowDays = 31;

    private static readonly Regex IsoDate = new(@"\A\d{4}-\d{2}-\d{2}\z", RegexOptions.CultureInvariant);

    /// <inheritdoc />
    public async Task EnqueueAsync(string trigger, string reason, int? locationId, CancellationToken ct)
    {
        try
        {
            var result = await QueueAsync(new PeopleRunRequest(trigger, "system", Reason: reason, LocationId: locationId), ct);
            if (!result.Queued)
                logger.LogInformation("[PeopleAgentTrigger] {Trigger} run not queued ({Refusal}).", trigger, result.Refusal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Event-driven callers (timers, change feeds) must not fail because the assistant could not queue.
            logger.LogWarning(ex, "[PeopleAgentTrigger] Could not queue {Trigger} run.", trigger);
        }
    }

    /// <summary>
    /// Pure gate shared by every trigger: returns the refusal reason or null when the run may be queued
    /// (the daily budget and cool-down are checked afterwards, against storage).
    /// </summary>
    public static string? Gate(PeopleAgentConfig current, string trigger, bool hasActiveRun, bool automaticHandoff = true)
    {
        if (!PeopleAgentTriggerNames.IsKnown(trigger)) return Invalid;
        if (!current.Enabled) return Disabled;
        var handoff = PeopleAgentTriggerNames.IsHandoff(trigger);
        if (!(handoff ? current.AllowsHandoff(trigger, automaticHandoff) : current.Allows(trigger))) return TriggerOff;
        // A run is already working on the same data; event triggers coalesce and manual requests wait.
        // Hand-offs carry their own context, so they queue behind the active run instead.
        if (hasActiveRun && !handoff) return Active;
        return null;
    }

    /// <summary>Validates and queues one run; returns the refusal reason when it is not queued.</summary>
    public virtual async Task<PeopleRunQueueResult> QueueAsync(PeopleRunRequest request, CancellationToken ct = default)
    {
        if (!TryNormalise(request, out var normalised)) return new(null, Invalid);
        var current = await config.GetConfigAsync();
        var handoff = PeopleAgentTriggerNames.IsHandoff(normalised.Trigger);
        var refusal = Gate(current, normalised.Trigger, !handoff && await runs.HasActiveRunAsync(), normalised.AutomaticHandoff);
        if (refusal is not null) return new(null, refusal);

        var now = DateTimeOffset.UtcNow;
        if (normalised.Trigger == PeopleAgentTriggerNames.CoverageGap && normalised.LocationId is { } location &&
            !await config.TryClaimCoverageCooldownAsync(location, current.CoverageCooldownHours, now))
            return new(null, Cooldown);
        if (!await config.TryConsumeDailyRunAsync(current.MaxRunsPerDay, now))
            return new(null, Budget);

        var runId = await runs.CreateRunAsync(normalised.Trigger, EffectiveMode(current.Mode, handoff), normalised.RequestedBy,
            normalised.From, normalised.To, normalised.LocationId, normalised.SourceHandoffId);
        await runs.EnqueueAsync(new PeopleAgentQueueMessage(runId, normalised.Trigger, normalised.Prompt,
            normalised.From, normalised.To, normalised.LocationId, normalised.Reason,
            normalised.SourceHandoffId, normalised.HandoffSummary, AutomaticHandoff: normalised.AutomaticHandoff));
        logger.LogInformation("[PeopleAgentTrigger] Queued {Trigger} run {RunId}.", normalised.Trigger, runId);
        return new(runId, null);
    }

    public static PeopleAgentMode EffectiveMode(PeopleAgentMode mode, bool handoff) =>
        handoff && mode == PeopleAgentMode.FullyAutonomous ? PeopleAgentMode.ProposePending : mode;

    /// <summary>Cleans free text and checks the optional date window (ISO dates, from ≤ to, ≤ 31 days).</summary>
    public static bool TryNormalise(PeopleRunRequest request, out PeopleRunRequest normalised)
    {
        normalised = request;
        if (!PeopleAgentTriggerNames.IsKnown(request.Trigger)) return false;
        if (request.LocationId is <= 0) return false;
        DateOnly? from = null, to = null;
        if (request.From is not null)
        {
            if (!IsoDate.IsMatch(request.From) || !DateOnly.TryParse(request.From, System.Globalization.CultureInfo.InvariantCulture, out var f))
                return false;
            from = f;
        }
        if (request.To is not null)
        {
            if (!IsoDate.IsMatch(request.To) || !DateOnly.TryParse(request.To, System.Globalization.CultureInfo.InvariantCulture, out var t))
                return false;
            to = t;
        }
        if (from is { } a && to is { } b && (b < a || b.DayNumber - a.DayNumber > MaxWindowDays)) return false;

        normalised = request with
        {
            Prompt = Clip(request.Prompt, MaxPromptLength),
            Reason = Clip(request.Reason, MaxReasonLength),
            HandoffSummary = Clip(request.HandoffSummary, PeopleProposalValidator.MaxTextLength),
            RequestedBy = request.RequestedBy is { Length: > 200 } r ? r[..200] : request.RequestedBy,
        };
        return true;
    }

    private static string? Clip(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = ManufacturingActivityEvidence.CleanText(text).Trim();
        if (clean.Length == 0) return null;
        return clean.Length > max ? clean[..max] : clean;
    }
}
