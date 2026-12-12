using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Manages manufacturing agent run records and queue-depth metrics in Azure Table Storage.
///
/// Each run tracks the full lifecycle of a single agent invocation:
///   pending → running → completed | retrying → … → completed | failed
///
/// Intra-run progress is stored as a JSON array in StepsJson, updated via the
/// step-callback endpoint as the hosted agent progresses through its work.
/// </summary>
public class ManufacturingAgentRunService
{
    internal const string TableName    = "awManufacturingAgentRuns";
    internal const string QueueName    = "manufacturing-agent-queue";
    internal const string PoisonSuffix = "-poison";
    private  const string PartitionKey = "runs";

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ILogger<ManufacturingAgentRunService> _logger;
    private readonly string _tableServiceUri;
    private readonly string _queueServiceUri;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _storageTable;

    public ManufacturingAgentRunService(
        ILogger<ManufacturingAgentRunService> logger,
        string tableServiceUri,
        string queueServiceUri,
        WebPubSubService publisher,
        TableClient? storageTable = null)
    {
        _logger          = logger;
        _tableServiceUri = tableServiceUri;
        _queueServiceUri = queueServiceUri;
        _publisher = publisher;
        _storageTable = storageTable;
    }

    // ── Table client ──────────────────────────────────────────────────────────

    private async Task<TableClient> GetTableClientAsync()
    {
        return _storageTable ?? new NotifyingTableClient(new Uri(_tableServiceUri), TableName, new DefaultAzureCredential(), _publisher, "manufacturing-agent");
    }

    // ── Run lifecycle ─────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a run record in <c>pending</c> state at enqueue time.
    /// Returns the new RunId (GUID string).
    /// </summary>
    public async Task<string> CreateRunAsync(int salesOrderId, int customerId, ManufacturingAgentMode mode)
    {
        var runId  = Guid.NewGuid().ToString();
        var entity = new ManufacturingAgentRunEntity
        {
            PartitionKey = PartitionKey,
            RowKey       = ManufacturingAgentRunEntity.NewRowKey(runId),
            RunId        = runId,
            SalesOrderId = salesOrderId,
            CustomerId   = customerId,
            Mode         = (int)mode,
            Status       = "pending",
            EnqueuedAt   = DateTimeOffset.UtcNow,
        };

        var table = await GetTableClientAsync();
        await table.AddEntityAsync(entity);
        _logger.LogInformation("[AgentRun] Created run {RunId} for order {SalesOrderId}", runId, salesOrderId);
        return runId;
    }

    /// <summary>Transitions a run from pending → running.</summary>
    public async Task StartRunAsync(string runId)
        => await PatchRunAsync(runId, e =>
        {
            e.Status    = "running";
            e.StartedAt = DateTimeOffset.UtcNow;
            e.WaitingForModelCapacity = false;
        });

    /// <summary>Appends a new step to StepsJson with status=started.</summary>
    public async Task AddStepAsync(string runId, string key, string label)
        => await PatchRunAsync(runId, e =>
        {
            var steps  = ParseSteps(e.StepsJson);
            steps.RemoveAll(s => s.Key == key); // idempotent
            steps.Add(new AgentStep(key,
                ManufacturingActivityEvidence.CleanText(label), DateTimeOffset.UtcNow, null));
            e.StepsJson = JsonSerializer.Serialize(steps, JsonOpts);
        });

    /// <summary>Marks an existing step as completed.</summary>
    public async Task CompleteStepAsync(string runId, string key)
        => await PatchRunAsync(runId, e =>
        {
            var steps = ParseSteps(e.StepsJson);
            var step  = steps.FirstOrDefault(s => s.Key == key);
            if (step != null)
            {
                var idx = steps.IndexOf(step);
                steps[idx] = step with { CompletedAt = DateTimeOffset.UtcNow };
            }
            e.StepsJson = JsonSerializer.Serialize(steps, JsonOpts);
        });

    /// <summary>Transitions a run to completed with findings.</summary>
    public async Task CompleteRunAsync(
        string runId,
        string? findingsSummary,
        IEnumerable<string>? toolsUsed,
        IEnumerable<string>? proposalIds,
        IEnumerable<string>? actionsExecuted,
        string? toolEvidenceJson = null,
        string? metricsJson = null,
        IReadOnlyCollection<ManufacturingAttentionItem>? attention = null)
        => await PatchRunAsync(runId, e =>
        {
            e.Status         = "completed";
            e.AttentionJson  = ManufacturingAttentionItem.Serialize(attention);
            e.NeedsAttention = e.AttentionJson != null;
            e.CompletedAt    = DateTimeOffset.UtcNow;
            e.FindingsSummary = findingsSummary == null ? null : ManufacturingActivityEvidence.CleanText(findingsSummary);
            if (toolsUsed != null)       e.ToolsUsed       = JsonSerializer.Serialize(toolsUsed.Where(
                name => System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]{1,160}\z")));
            if (proposalIds != null)     e.ProposalIds     = JsonSerializer.Serialize(proposalIds);
            if (actionsExecuted != null) e.ActionsExecuted = JsonSerializer.Serialize(actionsExecuted.Select(ManufacturingActivityEvidence.CleanText));
            e.ToolEvidenceJson = toolEvidenceJson;
            SetMetrics(e, metricsJson);
        });

    /// <summary>Saves projected evidence before the hosted envelope is accepted or rejected.</summary>
    public Task RecordEvidenceAsync(string runId, string toolEvidenceJson, string metricsJson) =>
        PatchRunAsync(runId, e =>
        {
            e.ToolEvidenceJson = toolEvidenceJson;
            SetMetrics(e, metricsJson);
        });

    /// <summary>Transitions a run to retrying with backoff metadata.</summary>
    public async Task RetryRunAsync(string runId, int newRetryCount, DateTimeOffset retryAfter, string error)
        => await PatchRunAsync(runId, e =>
        {
            e.Status        = "retrying";
            e.RetryCount    = newRetryCount;
            e.RetryAfterUtc = retryAfter;
            e.LastError     = SafeError(error);
            e.WaitingForModelCapacity = false;
        });

    /// <summary>
    /// Marks a run as waiting for the shared model-capacity backoff. Leaves RetryCount
    /// unchanged: throttling is not a failure of this run.
    /// </summary>
    public async Task WaitForModelCapacityAsync(string runId, DateTimeOffset retryAfter, string reason)
        => await PatchRunAsync(runId, e =>
        {
            e.Status        = "retrying";
            e.RetryAfterUtc = retryAfter;
            e.LastError     = SafeError(reason);
            e.WaitingForModelCapacity = true;
        });

    /// <summary>Transitions a run to failed (max retries exceeded).</summary>
    public async Task FailRunAsync(string runId, string error)
        => await PatchRunAsync(runId, e =>
        {
            e.Status      = "failed";
            e.CompletedAt = DateTimeOffset.UtcNow;
            e.LastError   = SafeError(error);
        });

    // ── Queries ───────────────────────────────────────────────────────────────

    /// <summary>Returns the most recent <paramref name="limit"/> runs, newest first.</summary>
    public async Task<List<ManufacturingAgentRunEntity>> ListRecentAsync(int limit = 20)
    {
        var table   = await GetTableClientAsync();
        var results = new List<ManufacturingAgentRunEntity>();

        await foreach (var entity in table.QueryAsync<ManufacturingAgentRunEntity>(
            e => e.PartitionKey == PartitionKey))
        {
            await HydrateAsync(table, entity);
            results.Add(entity);
            if (results.Count >= limit) break;
        }

        return results; // RowKey ordering gives newest-first
    }

    public async Task<ManufacturingActivityPage> ListHistoryAsync(
        int limit, string? before, string? status, DateTimeOffset? from, DateTimeOffset? to, string? search)
    {
        var table = await GetTableClientAsync();
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}");
        if (!string.IsNullOrEmpty(before)) filter += " and " + TableClient.CreateQueryFilter($"RowKey gt {before}");
        filter += StatusFilter(status);
        if (from.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt ge {from.Value}");
        if (to.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt lt {to.Value}");
        var items = new List<ManufacturingAgentRunEntity>();
        string? lastScanned = null;
        var scanned = 0;
        await foreach (var run in table.QueryAsync<ManufacturingAgentRunEntity>(filter, maxPerPage: 100))
        {
            // Read one look-ahead row without advancing the cursor.
            if (items.Count == limit || scanned == 250)
                return new(items, lastScanned);
            lastScanned = run.RowKey;
            scanned++;
            await HydrateAsync(table, run);
            if (string.IsNullOrWhiteSpace(search) || MatchesSearch(run, search.Trim())) items.Add(run);
        }
        return new(items, null);
    }

    /// <summary>"attention" selects runs with escalated supply bottlenecks; other values match Status.</summary>
    public const string AttentionStatus = "attention";

    private static string StatusFilter(string? status) =>
        string.IsNullOrEmpty(status) ? string.Empty
        : status == AttentionStatus ? " and " + TableClient.CreateQueryFilter($"NeedsAttention eq {true}")
        : " and " + TableClient.CreateQueryFilter($"Status eq {status}");

    /// <summary>Stores metrics and mirrors their usage counts into list-safe columns.</summary>
    public static void SetMetrics(ManufacturingAgentRunEntity entity, string? metricsJson)
    {
        entity.MetricsJson = metricsJson;
        var usage = ReadUsage(metricsJson);
        entity.Model = usage.Model;
        entity.InputTokens = usage.InputTokens;
        entity.OutputTokens = usage.OutputTokens;
        entity.CachedTokens = usage.CachedTokens;
    }

    public static ManufacturingRunUsage ReadUsage(string? metricsJson)
    {
        if (string.IsNullOrEmpty(metricsJson)) return new(null, null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(metricsJson);
            var m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object) return new(null, null, null, null);
            static long? Count(JsonElement e, string key) =>
                e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
            var model = m.TryGetProperty("model", out var reported) && reported.ValueKind == JsonValueKind.String
                ? reported.GetString() : null;
            return new(model, Count(m, "input_tokens"), Count(m, "output_tokens"), Count(m, "cached_tokens"));
        }
        catch (JsonException) { return new(null, null, null, null); }
    }

    /// <summary>
    /// Reads usage for every run in a status/time range without paging limits. Selects only
    /// usage columns; rows written before the columns existed fall back to their metrics.
    /// </summary>
    public async Task<List<ManufacturingRunUsage>> ListHistoryUsageAsync(
        string? status, DateTimeOffset? from, CancellationToken cancellationToken = default)
    {
        var table = await GetTableClientAsync();
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}");
        filter += StatusFilter(status);
        if (from.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt ge {from.Value}");
        var usage = new List<ManufacturingRunUsage>();
        await foreach (var run in table.QueryAsync<ManufacturingAgentRunEntity>(filter, maxPerPage: 1000,
            select: [nameof(ManufacturingAgentRunEntity.Model), nameof(ManufacturingAgentRunEntity.InputTokens),
                nameof(ManufacturingAgentRunEntity.OutputTokens), nameof(ManufacturingAgentRunEntity.CachedTokens),
                nameof(ManufacturingAgentRunEntity.MetricsJson), nameof(ManufacturingAgentRunEntity.DetailPartitionKey),
                nameof(ManufacturingAgentRunEntity.DetailChunkCount)],
            cancellationToken: cancellationToken))
        {
            if (run.InputTokens.HasValue || run.OutputTokens.HasValue)
            {
                usage.Add(new(run.Model, run.InputTokens, run.OutputTokens, run.CachedTokens));
                continue;
            }
            if (run.MetricsJson == null && run.DetailChunkCount > 0) await HydrateAsync(table, run);
            usage.Add(ReadUsage(run.MetricsJson));
        }
        return usage;
    }

    public static bool MatchesSearch(ManufacturingAgentRunEntity run, string search) =>
        new[] { run.RunId, run.SalesOrderId.ToString(), run.Status, run.FindingsSummary,
            run.ToolsUsed, run.ActionsExecuted, run.StepsJson }
        .Any(value => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Gets a single run by RunId, or null if not found.</summary>
    public async Task<ManufacturingAgentRunEntity?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        var table = await GetTableClientAsync();
        await foreach (var entity in table.QueryAsync<ManufacturingAgentRunEntity>(
            e => e.PartitionKey == PartitionKey && e.RunId == runId, cancellationToken: cancellationToken))
        {
            await HydrateAsync(table, entity);
            return entity;
        }
        return null;
    }

    // ── Queue status ──────────────────────────────────────────────────────────

    /// <summary>
    /// Returns approximate queue depths for the main and poison queues,
    /// plus an estimated drain time derived from recent run throughput.
    /// </summary>
    public async Task<ManufacturingAgentQueueStatus> GetQueueStatusAsync()
    {
        var queueSvcClient = new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential());
        var mainQueue      = queueSvcClient.GetQueueClient(QueueName);
        var poisonQueue    = queueSvcClient.GetQueueClient(QueueName + PoisonSuffix);

        int pending    = 0;
        int poisonDepth = 0;
        bool isProcessing = false;

        try
        {
            var props  = await mainQueue.GetPropertiesAsync();
            pending    = props.Value.ApproximateMessagesCount;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AgentRun] Could not read main queue depth.");
        }

        try
        {
            var props   = await poisonQueue.GetPropertiesAsync();
            poisonDepth = props.Value.ApproximateMessagesCount;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[AgentRun] Could not read poison queue depth.");
        }

        // Estimate throughput from runs completed in the last 10 minutes
        var table = await GetTableClientAsync();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        int completedRecent = 0;
        double totalElapsedSec = 0;

        await foreach (var e in table.QueryAsync<ManufacturingAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "completed"))
        {
            if (e.CompletedAt.HasValue && e.CompletedAt > cutoff && e.StartedAt.HasValue)
            {
                completedRecent++;
                totalElapsedSec += (e.CompletedAt.Value - e.StartedAt.Value).TotalSeconds;
                isProcessing = true; // at least one completed recently
            }

            if (completedRecent >= 20) break; // enough sample
        }

        // Check for a currently-running entry
        await foreach (var e in table.QueryAsync<ManufacturingAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "running"))
        {
            isProcessing = true;
            break;
        }

        double? estimatedDrainMinutes = null;
        DateTimeOffset? lastCompletedAt = null;

        if (completedRecent > 0)
        {
            var avgSec           = totalElapsedSec / completedRecent;
            var throughputPerMin = 60.0 / avgSec;
            estimatedDrainMinutes = pending > 0 ? Math.Round(pending / throughputPerMin, 1) : 0;
        }

        // Find last completed run time
        await foreach (var e in table.QueryAsync<ManufacturingAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "completed"))
        {
            lastCompletedAt = e.CompletedAt;
            break; // newest-first ordering, first match is the latest
        }

        return new ManufacturingAgentQueueStatus(
            Pending: pending,
            PoisonQueue: poisonDepth,
            IsProcessing: isProcessing,
            LastCompletedAt: lastCompletedAt,
            EstimatedDrainMinutes: estimatedDrainMinutes);
    }

    /// <summary>Clears all messages from the main agent queue.</summary>
    public async Task ClearQueueAsync()
    {
        var queueSvcClient = new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential());
        var mainQueue      = queueSvcClient.GetQueueClient(QueueName);
        await mainQueue.ClearMessagesAsync();
        _logger.LogInformation("[AgentRun] Agent queue cleared.");
    }

    /// <summary>Clears all messages from the poison queue.</summary>
    public async Task ClearPoisonQueueAsync()
    {
        var queueSvcClient = new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential());
        var poisonQueue    = queueSvcClient.GetQueueClient(QueueName + PoisonSuffix);
        await poisonQueue.ClearMessagesAsync();
        _logger.LogInformation("[AgentRun] Agent poison queue cleared.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string SafeError(string error)
    {
        var safe = ManufacturingActivityEvidence.CleanText(error);
        return safe[..Math.Min(safe.Length, 500)];
    }

    private async Task PatchRunAsync(string runId, Action<ManufacturingAgentRunEntity> patch)
    {
        var entity = await GetRunAsync(runId);
        if (entity == null)
        {
            _logger.LogWarning("[AgentRun] Run {RunId} not found for patch.", runId);
            return;
        }

        patch(entity);
        var table = await GetTableClientAsync();
        var previousPartition = entity.DetailPartitionKey;
        var previousCount = entity.DetailChunkCount;
        var details = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["findingsSummary"] = entity.FindingsSummary,
            ["toolsUsed"] = entity.ToolsUsed,
            ["proposalIds"] = entity.ProposalIds,
            ["actionsExecuted"] = entity.ActionsExecuted,
            ["stepsJson"] = entity.StepsJson,
            ["toolEvidenceJson"] = entity.ToolEvidenceJson,
            ["metricsJson"] = entity.MetricsJson,
        });
        entity.DetailPartitionKey = null;
        entity.DetailChunkCount = 0;
        if (details.Length > DetailChunkSize)
        {
            entity.DetailPartitionKey = $"details-{runId}-{Guid.NewGuid():N}";
            var chunks = SplitDetails(details).ToArray();
            for (var i = 0; i < chunks.Length; i++)
                await table.AddEntityAsync(new TableEntity(entity.DetailPartitionKey, $"{i:D6}") { ["Text"] = chunks[i] });
            entity.DetailChunkCount = chunks.Length;
            entity.FindingsSummary = entity.ToolsUsed = entity.ProposalIds = entity.ActionsExecuted =
                entity.StepsJson = entity.ToolEvidenceJson = entity.MetricsJson = null;
        }
        await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        if (previousPartition != null)
        {
            try
            {
                for (var i = 0; i < previousCount; i++)
                    await table.DeleteEntityAsync(previousPartition, $"{i:D6}");
            }
            catch (RequestFailedException ex) { _logger.LogWarning(ex, "[AgentRun] Could not clean superseded detail chunks."); }
        }
    }

    // Below the 64 KiB UTF-16 string-property limit; every chunk entity remains far below 1 MiB.
    public const int DetailChunkSize = 24_000;

    public static IEnumerable<string> SplitDetails(string details)
    {
        for (var offset = 0; offset < details.Length;)
        {
            var length = Math.Min(DetailChunkSize, details.Length - offset);
            if (offset + length < details.Length && char.IsHighSurrogate(details[offset + length - 1])) length--;
            yield return details.Substring(offset, length);
            offset += length;
        }
    }

    private static async Task HydrateAsync(TableClient table, ManufacturingAgentRunEntity entity)
    {
        if (entity.DetailPartitionKey == null || entity.DetailChunkCount == 0) return;
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < entity.DetailChunkCount; i++)
        {
            var chunk = await table.GetEntityAsync<TableEntity>(entity.DetailPartitionKey, $"{i:D6}");
            text.Append(chunk.Value.GetString("Text"));
        }
        var fields = JsonSerializer.Deserialize<Dictionary<string, string?>>(text.ToString())!;
        entity.FindingsSummary = fields.GetValueOrDefault("findingsSummary");
        entity.ToolsUsed = fields.GetValueOrDefault("toolsUsed");
        entity.ProposalIds = fields.GetValueOrDefault("proposalIds");
        entity.ActionsExecuted = fields.GetValueOrDefault("actionsExecuted");
        entity.StepsJson = fields.GetValueOrDefault("stepsJson");
        entity.ToolEvidenceJson = fields.GetValueOrDefault("toolEvidenceJson");
        entity.MetricsJson = fields.GetValueOrDefault("metricsJson");
    }

    private static List<AgentStep> ParseSteps(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<AgentStep>>(json, JsonOpts) ?? []; }
        catch { return []; }
    }
}

// ── Supporting types ──────────────────────────────────────────────────────────

public record AgentStep(
    string Key,
    string Label,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt);

public record ManufacturingActivityPage(List<ManufacturingAgentRunEntity> Items, string? NextCursor);

public record ManufacturingRunUsage(string? Model, long? InputTokens, long? OutputTokens, long? CachedTokens);

public record ManufacturingAgentQueueStatus(
    int Pending,
    int PoisonQueue,
    bool IsProcessing,
    DateTimeOffset? LastCompletedAt,
    double? EstimatedDrainMinutes);
