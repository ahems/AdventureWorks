using Azure;
using Azure.Data.Tables;

namespace api_functions.Models;

/// <summary>AI HR Assistant autonomy mode. Stored as int; disabling uses <see cref="PeopleAgentConfigEntity.Enabled"/>.</summary>
public enum PeopleAgentMode
{
    /// <summary>Findings only; no proposals are created.</summary>
    ReadOnly = 1,

    /// <summary>Every recommendation becomes a proposal a person must decide. Default.</summary>
    ProposePending = 2,

    /// <summary>Auto-executes only its own roster drafts and exception-free timecard approvals.</summary>
    FullyAutonomous = 3,
}

public enum FinanceHandoffPolicy
{
    Disabled,
    ManualOnly,
    AutomaticAndManual,
}

/// <summary>
/// Single configuration row for the AI HR Assistant.
/// Table awPeopleAgentConfig, PartitionKey = "config", RowKey = "people-agent". The same table also
/// holds the model-capacity backoff row (config/model-backoff), daily run counters (daily/yyyyMMdd)
/// and coverage cool-downs (cooldown/{locationId}-{yyyyMMdd}).
/// </summary>
public class PeopleAgentConfigEntity : ITableEntity
{
    public const int DefaultExceptionThreshold = 10;
    public const double DefaultCostHandoffThresholdUsd = 5000;
    public const int DefaultMaxRunsPerDay = 12;
    public const int DefaultCoverageCooldownHours = 24;

    public string PartitionKey { get; set; } = "config";
    public string RowKey       { get; set; } = "people-agent";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public int Mode { get; set; } = (int)PeopleAgentMode.ProposePending;
    public bool Enabled { get; set; } = true;
    public bool TriggerTimecardExceptions { get; set; } = true;
    public bool TriggerCoverageGap { get; set; } = true;
    public bool TriggerFinanceHandoff { get; set; } = true;
    public bool TriggerWeeklyRoster { get; set; }
    public bool AcceptFinanceHandoffs { get; set; } = true;
    public int? FinanceCollaboration { get; set; }
    public bool AcceptManufacturingRequests { get; set; } = true;
    public int ExceptionThreshold { get; set; } = DefaultExceptionThreshold;

    /// <summary>Stored as double: Table Storage has no decimal type.</summary>
    public double CostHandoffThresholdUsd { get; set; } = DefaultCostHandoffThresholdUsd;
    public int MaxRunsPerDay { get; set; } = DefaultMaxRunsPerDay;
    public int CoverageCooldownHours { get; set; } = DefaultCoverageCooldownHours;
    public string? UpdatedBy { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>Trigger switches; manual runs are always allowed.</summary>
public sealed record PeopleAgentTriggers(bool TimecardExceptions, bool CoverageGap, bool FinanceHandoff, bool WeeklyRoster)
{
    public bool Manual => true;
}

/// <summary>Effective AI HR Assistant configuration.</summary>
public sealed record PeopleAgentConfig(
    PeopleAgentMode Mode,
    bool Enabled,
    PeopleAgentTriggers Triggers,
    bool AcceptFinanceHandoffs,
    int ExceptionThreshold,
    decimal CostHandoffThresholdUsd,
    int MaxRunsPerDay,
    int CoverageCooldownHours,
    string? UpdatedBy,
    DateTimeOffset? UpdatedAt,
    FinanceHandoffPolicy? FinanceCollaboration = null,
    bool AcceptManufacturingRequests = true)
{
    public FinanceHandoffPolicy FinancePolicy => FinanceCollaboration ??
        (Triggers.FinanceHandoff && AcceptFinanceHandoffs
            ? FinanceHandoffPolicy.AutomaticAndManual : FinanceHandoffPolicy.Disabled);

    public bool AllowsHandoff(string trigger, bool automatic) => trigger switch
    {
        PeopleAgentTriggerNames.FinanceHandoff => FinancePolicy == FinanceHandoffPolicy.AutomaticAndManual ||
            (!automatic && FinancePolicy == FinanceHandoffPolicy.ManualOnly),
        PeopleAgentTriggerNames.ManufacturingHandoff => !automatic && AcceptManufacturingRequests,
        _ => false,
    };

    /// <summary>True when the trigger is known and switched on (manual is always on).</summary>
    public bool Allows(string trigger) => trigger switch
    {
        PeopleAgentTriggerNames.Manual => true,
        PeopleAgentTriggerNames.TimecardExceptions => Triggers.TimecardExceptions,
        PeopleAgentTriggerNames.CoverageGap => Triggers.CoverageGap,
        PeopleAgentTriggerNames.FinanceHandoff or PeopleAgentTriggerNames.ManufacturingHandoff =>
            AllowsHandoff(trigger, automatic: true),
        PeopleAgentTriggerNames.WeeklyRoster => Triggers.WeeklyRoster,
        _ => false,
    };
}

public static class PeopleAgentTriggerNames
{
    public const string Manual = "manual";
    public const string TimecardExceptions = "timecard-exceptions";
    public const string CoverageGap = "coverage-gap";
    public const string FinanceHandoff = "finance-handoff";
    public const string ManufacturingHandoff = "manufacturing-handoff";
    public const string WeeklyRoster = "weekly-roster";

    public static bool IsHandoff(string trigger) => trigger is FinanceHandoff or ManufacturingHandoff;

    public static bool IsKnown(string? trigger) =>
        trigger is Manual or TimecardExceptions or CoverageGap or FinanceHandoff or ManufacturingHandoff or WeeklyRoster;
}

/// <summary>
/// One AI HR Assistant run. Table awPeopleAgentRuns, PartitionKey = "runs",
/// RowKey = inverted-ms prefix + RunId (newest first).
/// </summary>
public class PeopleAgentRunEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "runs";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string RunId { get; set; } = string.Empty;

    /// <summary>manual | timecard-exceptions | coverage-gap | finance-handoff | weekly-roster</summary>
    public string Trigger { get; set; } = PeopleAgentTriggerNames.Manual;

    public int Mode { get; set; } = (int)PeopleAgentMode.ProposePending;

    /// <summary>queued | running | completed | failed | deferred</summary>
    public string Status { get; set; } = "queued";

    public string? RequestedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Optional date window the run plans for (yyyy-MM-dd).</summary>
    public string? FromDate { get; set; }
    public string? ToDate { get; set; }
    public int? LocationId { get; set; }

    public string? Summary { get; set; }
    public string? FindingsJson { get; set; }
    public string? HumanAttentionJson { get; set; }
    public string? ProposalIds { get; set; }

    /// <summary>JSON array of {targetAgent, summary} hand-offs the agent recommended.</summary>
    public string? RecommendedHandoffsJson { get; set; }

    /// <summary>Hand-off this run sent (Flow C) or recommended and a person sent.</summary>
    public string? HandoffId { get; set; }

    /// <summary>Hand-off that created this run (depth 1 — cannot auto-send another).</summary>
    public string? SourceHandoffId { get; set; }

    public string? StepsJson { get; set; }
    public string? ToolEvidenceJson { get; set; }
    public string? MetricsJson { get; set; }
    public string? Model { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedTokens { get; set; }

    public string? DetailPartitionKey { get; set; }
    public int DetailChunkCount { get; set; }

    public int RetryCount { get; set; }
    public DateTimeOffset? RetryAfterUtc { get; set; }
    public string? LastError { get; set; }
    public bool WaitingForModelCapacity { get; set; }

    public static string NewRowKey(string runId) =>
        $"{(long)(DateTimeOffset.MaxValue - DateTimeOffset.UtcNow).TotalMilliseconds:D20}-{runId}";
}

/// <summary>Queue message payload for people-agent-queue. Carries no PII.</summary>
public record PeopleAgentQueueMessage(
    string RunId,
    string Trigger,
    string? Prompt = null,
    string? From = null,
    string? To = null,
    int? LocationId = null,
    string? Reason = null,
    string? HandoffId = null,
    string? HandoffSummary = null,
    int RetryCount = 0,
    api_functions.Services.QueueTelemetryContext? Telemetry = null,
    int ThrottleCount = 0,
    bool AutomaticHandoff = true);

/// <summary>A humanAttention item reported by the HR agent.</summary>
public sealed record PeopleAttentionItem(string Reason, string? Detail, string? SuggestedAction);

/// <summary>A hand-off the HR agent recommends; a person (or Functions, at depth 0) sends it.</summary>
public sealed record PeopleRecommendedHandoff(string TargetAgent, string Summary);

/// <summary>
/// An AI HR Assistant recommendation. Table awPeopleProposals, PartitionKey = "proposals",
/// RowKey = inverted-ms prefix + ProposalId.
/// </summary>
public class PeopleProposalEntity : ITableEntity
{
    public const string RosterAssignment = "roster_assignment";
    public const string ApproveTimecards = "approve_timecards";
    public const string TimeOffDecision = "time_off_decision";
    public const string PayAdjustment = "pay_adjustment";
    public const string Transfer = "transfer";
    public const string HiringRequest = "hiring_request";
    public const string Advisory = "advisory";

    public string PartitionKey { get; set; } = "proposals";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string ProposalId { get; set; } = string.Empty;
    public string? RunId { get; set; }
    public string Kind { get; set; } = Advisory;
    public string Title { get; set; } = string.Empty;
    public string? Rationale { get; set; }

    /// <summary>pending | approved | rejected | executed | acknowledged | failed</summary>
    public string Status { get; set; } = "pending";
    public bool Executable { get; set; }

    /// <summary>JSON arrays of IDs.</summary>
    public string? RosterIdsJson { get; set; }
    public string? TimecardIdsJson { get; set; }
    public string? CandidateIdsJson { get; set; }

    public int? RequestId { get; set; }
    public int? BusinessEntityId { get; set; }
    public double? ProposedRate { get; set; }
    public int? DepartmentId { get; set; }
    public int? ShiftId { get; set; }

    /// <summary>Optional approve/reject for time_off_decision.</summary>
    public string? Decision { get; set; }
    public double? EstimatedCostImpactUsd { get; set; }

    /// <summary>finance-agent | manufacturing-agent | null</summary>
    public string? Handoff { get; set; }
    public string? HandoffId { get; set; }
    public string? HandoffStatus { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? Outcome { get; set; }
    public bool AutoExecuted { get; set; }

    public static string NewRowKey(string proposalId) =>
        $"{(long)(DateTimeOffset.MaxValue - DateTimeOffset.UtcNow).TotalMilliseconds:D20}-{proposalId}";
}

/// <summary>
/// One cross-agent hand-off. Table awAgentHandoffs, PartitionKey = "handoffs",
/// RowKey = "{sourceProposalId}-{targetAgent}" (one per pair; a second send is a duplicate).
/// </summary>
public class AgentHandoffEntity : ITableEntity
{
    public const string FinanceAgent = "finance-agent";
    public const string HrAgent = "hr-agent";
    public const string ManufacturingAgent = "manufacturing-agent";

    public string PartitionKey { get; set; } = "handoffs";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string HandoffId { get; set; } = string.Empty;
    public string SourceAgent { get; set; } = string.Empty;
    public string? SourceRunId { get; set; }
    public string SourceProposalId { get; set; } = string.Empty;
    public string TargetAgent { get; set; } = string.Empty;
    public string? TargetRunId { get; set; }
    public bool? Automatic { get; set; }
    public string? WorkDate { get; set; }

    /// <summary>sent | completed | failed | duplicate</summary>
    public string Status { get; set; } = "sent";
    public int Depth { get; set; }
    public string? Summary { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? Error { get; set; }
}
