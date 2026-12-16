using Azure;
using Azure.Data.Tables;

namespace api_functions.Models;

/// <summary>
/// Records one AI Finance Manager review from enqueue through completion.
/// Table awFinanceAgentRuns, PartitionKey = "runs", RowKey = inverted-ms prefix + RunId (newest first).
/// </summary>
public class FinanceAgentRunEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "runs";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string RunId { get; set; } = string.Empty;

    /// <summary>manual | cash-floor | runway | hr-handoff</summary>
    public string Trigger { get; set; } = "manual";

    /// <summary>The awAgentHandoffs hand-off that created this run (trigger hr-handoff).</summary>
    public string? SourceHandoffId { get; set; }

    /// <summary>Total cash and floor (USD) when the review was queued; doubles because tables have no decimal.</summary>
    public double CashUsd { get; set; }
    public double CashFloorUsd { get; set; }

    /// <summary>Mode at the time of invocation (cast from <see cref="FinanceAgentMode"/>).</summary>
    public int Mode { get; set; } = (int)FinanceAgentMode.ReadOnly;

    /// <summary>pending | running | retrying | completed | failed</summary>
    public string Status { get; set; } = "pending";

    public DateTimeOffset EnqueuedAt   { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt   { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public string? FindingsSummary { get; set; }

    /// <summary>JSON array of <see cref="FinanceRootCause"/>.</summary>
    public string? RootCausesJson { get; set; }

    /// <summary>JSON array of MCP tool names called.</summary>
    public string? ToolsUsed { get; set; }

    /// <summary>JSON array of proposal IDs created from recommendedActions.</summary>
    public string? ProposalIds { get; set; }

    /// <summary>JSON array of <see cref="FinanceExecutedAction"/> (FullyAutonomous).</summary>
    public string? ActionsExecuted { get; set; }

    /// <summary>JSON array of intra-run progress steps (see AgentStep).</summary>
    public string? StepsJson { get; set; }

    public string? ToolEvidenceJson { get; set; }
    public string? MetricsJson { get; set; }

    /// <summary>JSON array of recommended actions that need a person (advisory or other-agent handoffs).</summary>
    public string? AttentionJson { get; set; }

    /// <summary>Mirrors a non-empty AttentionJson so history can filter on it server-side.</summary>
    public bool NeedsAttention { get; set; }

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

/// <summary>Queue message payload for finance-agent-queue.</summary>
public record FinanceAgentQueueMessage(
    string RunId,
    string Trigger,
    decimal CashUsd,
    decimal CashFloorUsd,
    int RetryCount = 0,
    api_functions.Services.QueueTelemetryContext? Telemetry = null,
    int ThrottleCount = 0,
    string? HandoffId = null,
    string? HandoffSummary = null);

/// <summary>A root cause reported by the hosted finance agent.</summary>
public sealed record FinanceRootCause(string Title, string? Detail, string? Evidence, decimal? ImpactUsd);

/// <summary>An action the hosted finance agent executed itself (FullyAutonomous).</summary>
public sealed record FinanceExecutedAction(string? Tool, string? Target, string Summary);

/// <summary>A recommended action that needs a person rather than an executable proposal.</summary>
public sealed record FinanceAttentionItem(string Title, string? Handoff, string? ProposalId);
