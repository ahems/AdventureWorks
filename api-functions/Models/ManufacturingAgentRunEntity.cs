using Azure;
using Azure.Data.Tables;

namespace api_functions.Models;

/// <summary>
/// Records a single manufacturing agent invocation from enqueue through completion.
/// Stored in awManufacturingAgentRuns table.
/// PartitionKey = "runs", RowKey = inverted-tick prefix + RunId for newest-first ordering.
/// </summary>
public class ManufacturingAgentRunEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "runs";
    public string RowKey       { get; set; } = string.Empty;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    public string RunId { get; set; } = string.Empty;
    public int SalesOrderId { get; set; }
    public int CustomerId   { get; set; }

    /// <summary>Agent mode at the time of invocation (cast from <see cref="ManufacturingAgentMode"/>).</summary>
    public int Mode { get; set; } = (int)ManufacturingAgentMode.ReadOnly;

    /// <summary>pending | running | retrying | completed | failed</summary>
    public string Status { get; set; } = "pending";

    public DateTimeOffset EnqueuedAt   { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt   { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// The agent's response text — its findings summary.
    /// Persisted so the manufacturing UI can display it.
    /// </summary>
    public string? FindingsSummary { get; set; }

    /// <summary>JSON array of MCP tool names called, e.g. ["GetOrderDetails","CheckInventoryAvailability"].</summary>
    public string? ToolsUsed { get; set; }

    /// <summary>JSON array of proposal IDs created when Mode=ProposePending.</summary>
    public string? ProposalIds { get; set; }

    /// <summary>JSON array of action descriptions when Mode=FullyAutonomous, e.g. ["PlaceSupplyOrder(vendor=1, product=316, qty=100)"].</summary>
    public string? ActionsExecuted { get; set; }

    /// <summary>
    /// JSON array of intra-run progress steps emitted via the step-callback endpoint.
    /// Schema: [{ "key": string, "label": string, "startedAt": ISO8601, "completedAt": ISO8601? }]
    /// </summary>
    public string? StepsJson { get; set; }

    public string? ToolEvidenceJson { get; set; }
    public string? MetricsJson { get; set; }

    /// <summary>JSON array of supply bottlenecks the agent could not resolve (see ManufacturingAttentionItem).</summary>
    public string? AttentionJson { get; set; }

    /// <summary>Mirrors a non-empty AttentionJson so history can filter on it server-side.</summary>
    public bool NeedsAttention { get; set; }

    // Usage counts copied from MetricsJson so range cost totals never hydrate detail chunks.
    public string? Model { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedTokens { get; set; }

    // Large details live in immutable chunk rows in this same provisioned table.
    public string? DetailPartitionKey { get; set; }
    public int DetailChunkCount { get; set; }

    // ── Retry tracking ────────────────────────────────────────────────────────

    public int RetryCount { get; set; }
    public DateTimeOffset? RetryAfterUtc { get; set; }
    public string? LastError { get; set; }

    /// <summary>True while the run is deferred by the shared model-capacity backoff.</summary>
    public bool WaitingForModelCapacity { get; set; }

    // ── Helpers ───────────────────────────────────────────────────────────────

    public static string NewRowKey(string runId) =>
        $"{(long)(DateTimeOffset.MaxValue - DateTimeOffset.UtcNow).TotalMilliseconds:D20}-{runId}";
}

/// <summary>Queue message payload for the manufacturing-agent-queue.</summary>
public record ManufacturingAgentQueueMessage(
    int SalesOrderId,
    int CustomerId,
    string RunId,
    int RetryCount = 0,
    api_functions.Services.QueueTelemetryContext? Telemetry = null,
    int ThrottleCount = 0);

/// <summary>Step update payload posted by the hosted agent to the step-callback endpoint.</summary>
public record ManufacturingAgentStepUpdate(
    string Key,
    string Label,
    string Status); // "started" | "completed"
