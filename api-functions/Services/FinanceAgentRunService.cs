using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Manages AI Finance Manager run records, queueing and queue-depth metrics.
/// Mirrors <see cref="ManufacturingAgentRunService"/>:
///   pending → running → completed | retrying → … → completed | failed
/// </summary>
public class FinanceAgentRunService
{
    internal const string TableName    = "awFinanceAgentRuns";
    internal const string QueueName    = "finance-agent-queue";
    internal const string PoisonSuffix = "-poison";
    private  const string PartitionKey = "runs";
    public const string AttentionStatus = "attention";
    public const int DetailChunkSize = ManufacturingAgentRunService.DetailChunkSize;

    internal static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly Regex ToolName = new(@"\A[A-Za-z0-9_.-]{1,160}\z", RegexOptions.CultureInvariant);

    private readonly ILogger<FinanceAgentRunService> _logger;
    private readonly string _tableServiceUri;
    private readonly string _queueServiceUri;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _storageTable;

    public FinanceAgentRunService(
        ILogger<FinanceAgentRunService> logger,
        string tableServiceUri,
        string queueServiceUri,
        WebPubSubService publisher,
        TableClient? storageTable = null)
    {
        _logger          = logger;
        _tableServiceUri = tableServiceUri;
        _queueServiceUri = queueServiceUri;
        _publisher       = publisher;
        _storageTable    = storageTable;
    }

    private TableClient GetTableClient() =>
        _storageTable ?? new NotifyingTableClient(
            new Uri(_tableServiceUri), TableName, new DefaultAzureCredential(), _publisher, "finance-agent");

    private QueueServiceClient GetQueueService(bool base64 = false) =>
        base64
            ? new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential(),
                new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 })
            : new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential());

    // ── Run lifecycle ─────────────────────────────────────────────────────────

    /// <summary>Creates a run record in <c>pending</c> state. Returns the new RunId.</summary>
    public virtual async Task<string> CreateRunAsync(string trigger, decimal cashUsd, decimal cashFloorUsd, FinanceAgentMode mode,
        string? sourceHandoffId = null)
    {
        var runId = Guid.NewGuid().ToString();
        var entity = new FinanceAgentRunEntity
        {
            PartitionKey = PartitionKey,
            RowKey       = FinanceAgentRunEntity.NewRowKey(runId),
            RunId        = runId,
            Trigger      = trigger,
            CashUsd      = (double)cashUsd,
            CashFloorUsd = (double)cashFloorUsd,
            Mode         = (int)mode,
            Status       = "pending",
            EnqueuedAt   = DateTimeOffset.UtcNow,
            SourceHandoffId = sourceHandoffId,
        };
        await GetTableClient().AddEntityAsync(entity);
        _logger.LogInformation("[FinanceAgentRun] Created run {RunId} ({Trigger})", runId, trigger);
        return runId;
    }

    /// <summary>Sends the run to finance-agent-queue for the queue trigger to process.</summary>
    public virtual Task EnqueueAsync(FinanceAgentQueueMessage message, TimeSpan? visibilityTimeout = null)
    {
        var payload = JsonSerializer.Serialize(message, JsonOpts);
        return GetQueueService(base64: true).GetQueueClient(QueueName)
            .SendObservedMessageAsync(BinaryData.FromString(payload), visibilityTimeout: visibilityTimeout);
    }

    /// <summary>True when a run is pending, running or retrying (manual runs are refused meanwhile).</summary>
    public virtual async Task<bool> HasActiveRunAsync()
    {
        // Bounded so an abandoned run cannot block manual reviews indefinitely.
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {PartitionKey} and EnqueuedAt ge {since} and (Status eq {"pending"} or Status eq {"running"} or Status eq {"retrying"})");
        await foreach (var _ in GetTableClient().QueryAsync<TableEntity>(filter, maxPerPage: 1, select: ["RowKey"]))
            return true;
        return false;
    }

    public Task StartRunAsync(string runId)
        => PatchRunAsync(runId, e =>
        {
            e.Status    = "running";
            e.StartedAt = DateTimeOffset.UtcNow;
            e.WaitingForModelCapacity = false;
        });

    public Task AddStepAsync(string runId, string key, string label)
        => PatchRunAsync(runId, e =>
        {
            var steps = ParseSteps(e.StepsJson);
            steps.RemoveAll(s => s.Key == key);
            steps.Add(new AgentStep(key, ManufacturingActivityEvidence.CleanText(label), DateTimeOffset.UtcNow, null));
            e.StepsJson = JsonSerializer.Serialize(steps, JsonOpts);
        });

    public Task CompleteStepAsync(string runId, string key)
        => PatchRunAsync(runId, e =>
        {
            var steps = ParseSteps(e.StepsJson);
            var step  = steps.FirstOrDefault(s => s.Key == key);
            if (step != null) steps[steps.IndexOf(step)] = step with { CompletedAt = DateTimeOffset.UtcNow };
            e.StepsJson = JsonSerializer.Serialize(steps, JsonOpts);
        });

    /// <summary>Transitions a run to completed with findings.</summary>
    public Task CompleteRunAsync(
        string runId,
        string? findingsSummary,
        IReadOnlyCollection<FinanceRootCause>? rootCauses,
        IEnumerable<string>? toolsUsed,
        IEnumerable<string>? proposalIds,
        IReadOnlyCollection<FinanceExecutedAction>? actionsExecuted,
        string? toolEvidenceJson = null,
        string? metricsJson = null,
        IReadOnlyCollection<FinanceAttentionItem>? attention = null)
        => PatchRunAsync(runId, e =>
        {
            e.Status          = "completed";
            e.CompletedAt     = DateTimeOffset.UtcNow;
            e.LastError       = null;
            e.WaitingForModelCapacity = false;
            e.FindingsSummary = findingsSummary == null ? null : ManufacturingActivityEvidence.CleanText(findingsSummary);
            e.RootCausesJson  = rootCauses is { Count: > 0 } ? JsonSerializer.Serialize(rootCauses, JsonOpts) : null;
            if (toolsUsed != null)
                e.ToolsUsed = JsonSerializer.Serialize(toolsUsed.Where(name => ToolName.IsMatch(name)).Distinct(StringComparer.Ordinal));
            if (proposalIds != null) e.ProposalIds = JsonSerializer.Serialize(proposalIds);
            if (actionsExecuted != null) e.ActionsExecuted = JsonSerializer.Serialize(actionsExecuted, JsonOpts);
            e.AttentionJson  = attention is { Count: > 0 } ? JsonSerializer.Serialize(attention, JsonOpts) : null;
            e.NeedsAttention = e.AttentionJson != null;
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

    public Task RetryRunAsync(string runId, int newRetryCount, DateTimeOffset retryAfter, string error)
        => PatchRunAsync(runId, e =>
        {
            e.Status        = "retrying";
            e.RetryCount    = newRetryCount;
            e.RetryAfterUtc = retryAfter;
            e.LastError     = SafeError(error);
            e.WaitingForModelCapacity = false;
        });

    /// <summary>Waits for the shared model-capacity backoff; RetryCount is unchanged.</summary>
    public Task WaitForModelCapacityAsync(string runId, DateTimeOffset retryAfter, string reason)
        => PatchRunAsync(runId, e =>
        {
            e.Status        = "retrying";
            e.RetryAfterUtc = retryAfter;
            e.LastError     = SafeError(reason);
            e.WaitingForModelCapacity = true;
        });

    public Task FailRunAsync(string runId, string error)
        => PatchRunAsync(runId, e =>
        {
            e.Status      = "failed";
            e.CompletedAt = DateTimeOffset.UtcNow;
            e.LastError   = SafeError(error);
        });

    // ── Queries ───────────────────────────────────────────────────────────────

    public async Task<List<FinanceAgentRunEntity>> ListRecentAsync(int limit = 20)
    {
        var table   = GetTableClient();
        var results = new List<FinanceAgentRunEntity>();
        await foreach (var entity in table.QueryAsync<FinanceAgentRunEntity>(e => e.PartitionKey == PartitionKey))
        {
            await HydrateAsync(table, entity);
            results.Add(entity);
            if (results.Count >= limit) break;
        }
        return results;
    }

    public async Task<FinanceActivityPage> ListHistoryAsync(
        int limit, string? before, string? status, DateTimeOffset? from, DateTimeOffset? to, string? search)
    {
        var table = GetTableClient();
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}");
        if (!string.IsNullOrEmpty(before)) filter += " and " + TableClient.CreateQueryFilter($"RowKey gt {before}");
        filter += StatusFilter(status);
        if (from.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt ge {from.Value}");
        if (to.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt lt {to.Value}");
        var items = new List<FinanceAgentRunEntity>();
        string? lastScanned = null;
        var scanned = 0;
        await foreach (var run in table.QueryAsync<FinanceAgentRunEntity>(filter, maxPerPage: 100))
        {
            if (items.Count == limit || scanned == 250)
                return new(items, lastScanned);
            lastScanned = run.RowKey;
            scanned++;
            await HydrateAsync(table, run);
            if (string.IsNullOrWhiteSpace(search) || MatchesSearch(run, search.Trim())) items.Add(run);
        }
        return new(items, null);
    }

    private static string StatusFilter(string? status) =>
        string.IsNullOrEmpty(status) ? string.Empty
        : status == AttentionStatus ? " and " + TableClient.CreateQueryFilter($"NeedsAttention eq {true}")
        : " and " + TableClient.CreateQueryFilter($"Status eq {status}");

    public static void SetMetrics(FinanceAgentRunEntity entity, string? metricsJson)
    {
        entity.MetricsJson = metricsJson;
        var usage = ManufacturingAgentRunService.ReadUsage(metricsJson);
        entity.Model = usage.Model;
        entity.InputTokens = usage.InputTokens;
        entity.OutputTokens = usage.OutputTokens;
        entity.CachedTokens = usage.CachedTokens;
    }

    public async Task<List<ManufacturingRunUsage>> ListHistoryUsageAsync(
        string? status, DateTimeOffset? from, CancellationToken cancellationToken = default)
    {
        var table = GetTableClient();
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}");
        filter += StatusFilter(status);
        if (from.HasValue) filter += " and " + TableClient.CreateQueryFilter($"EnqueuedAt ge {from.Value}");
        var usage = new List<ManufacturingRunUsage>();
        await foreach (var run in table.QueryAsync<FinanceAgentRunEntity>(filter, maxPerPage: 1000,
            select: [nameof(FinanceAgentRunEntity.Model), nameof(FinanceAgentRunEntity.InputTokens),
                nameof(FinanceAgentRunEntity.OutputTokens), nameof(FinanceAgentRunEntity.CachedTokens),
                nameof(FinanceAgentRunEntity.MetricsJson), nameof(FinanceAgentRunEntity.DetailPartitionKey),
                nameof(FinanceAgentRunEntity.DetailChunkCount)],
            cancellationToken: cancellationToken))
        {
            if (run.InputTokens.HasValue || run.OutputTokens.HasValue)
            {
                usage.Add(new(run.Model, run.InputTokens, run.OutputTokens, run.CachedTokens));
                continue;
            }
            if (run.MetricsJson == null && run.DetailChunkCount > 0) await HydrateAsync(table, run);
            usage.Add(ManufacturingAgentRunService.ReadUsage(run.MetricsJson));
        }
        return usage;
    }

    public static bool MatchesSearch(FinanceAgentRunEntity run, string search) =>
        new[] { run.RunId, run.Trigger, run.Status, run.FindingsSummary, run.RootCausesJson,
            run.ToolsUsed, run.ActionsExecuted, run.StepsJson }
        .Any(value => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);

    public async Task<FinanceAgentRunEntity?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        var table = GetTableClient();
        await foreach (var entity in table.QueryAsync<FinanceAgentRunEntity>(
            e => e.PartitionKey == PartitionKey && e.RunId == runId, cancellationToken: cancellationToken))
        {
            await HydrateAsync(table, entity);
            return entity;
        }
        return null;
    }

    // ── Queue status ──────────────────────────────────────────────────────────

    public async Task<ManufacturingAgentQueueStatus> GetQueueStatusAsync()
    {
        var queues      = GetQueueService();
        var mainQueue   = queues.GetQueueClient(QueueName);
        var poisonQueue = queues.GetQueueClient(QueueName + PoisonSuffix);
        int pending = 0, poisonDepth = 0;
        var isProcessing = false;

        try { pending = (await mainQueue.GetPropertiesAsync()).Value.ApproximateMessagesCount; }
        catch (Exception ex) { _logger.LogWarning(ex, "[FinanceAgentRun] Could not read main queue depth."); }
        try { poisonDepth = (await poisonQueue.GetPropertiesAsync()).Value.ApproximateMessagesCount; }
        catch (Exception ex) { _logger.LogWarning(ex, "[FinanceAgentRun] Could not read poison queue depth."); }

        var table = GetTableClient();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        int completedRecent = 0;
        double totalElapsedSec = 0;
        DateTimeOffset? lastCompletedAt = null;
        await foreach (var e in table.QueryAsync<FinanceAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "completed"))
        {
            lastCompletedAt ??= e.CompletedAt;
            if (e.CompletedAt.HasValue && e.CompletedAt > cutoff && e.StartedAt.HasValue)
            {
                completedRecent++;
                totalElapsedSec += (e.CompletedAt.Value - e.StartedAt.Value).TotalSeconds;
                isProcessing = true;
            }
            if (completedRecent >= 20) break;
        }
        await foreach (var _ in table.QueryAsync<FinanceAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "running"))
        {
            isProcessing = true;
            break;
        }

        double? estimatedDrainMinutes = null;
        if (completedRecent > 0)
        {
            var throughputPerMin = 60.0 / (totalElapsedSec / completedRecent);
            estimatedDrainMinutes = pending > 0 ? Math.Round(pending / throughputPerMin, 1) : 0;
        }
        return new ManufacturingAgentQueueStatus(pending, poisonDepth, isProcessing, lastCompletedAt, estimatedDrainMinutes);
    }

    public async Task ClearQueueAsync()
    {
        await GetQueueService().GetQueueClient(QueueName).ClearMessagesAsync();
        _logger.LogInformation("[FinanceAgentRun] Agent queue cleared.");
    }

    public async Task ClearPoisonQueueAsync()
    {
        await GetQueueService().GetQueueClient(QueueName + PoisonSuffix).ClearMessagesAsync();
        _logger.LogInformation("[FinanceAgentRun] Agent poison queue cleared.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string SafeError(string error)
    {
        var safe = ManufacturingActivityEvidence.CleanText(error);
        return safe[..Math.Min(safe.Length, 500)];
    }

    private async Task PatchRunAsync(string runId, Action<FinanceAgentRunEntity> patch)
    {
        var entity = await GetRunAsync(runId);
        if (entity == null)
        {
            _logger.LogWarning("[FinanceAgentRun] Run {RunId} not found for patch.", runId);
            return;
        }

        patch(entity);
        var table = GetTableClient();
        var previousPartition = entity.DetailPartitionKey;
        var previousCount = entity.DetailChunkCount;
        var details = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["findingsSummary"] = entity.FindingsSummary,
            ["rootCausesJson"] = entity.RootCausesJson,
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
            var chunks = ManufacturingAgentRunService.SplitDetails(details).ToArray();
            for (var i = 0; i < chunks.Length; i++)
                await table.AddEntityAsync(new TableEntity(entity.DetailPartitionKey, $"{i:D6}") { ["Text"] = chunks[i] });
            entity.DetailChunkCount = chunks.Length;
            entity.FindingsSummary = entity.RootCausesJson = entity.ToolsUsed = entity.ProposalIds =
                entity.ActionsExecuted = entity.StepsJson = entity.ToolEvidenceJson = entity.MetricsJson = null;
        }
        await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        if (previousPartition != null)
        {
            try
            {
                for (var i = 0; i < previousCount; i++)
                    await table.DeleteEntityAsync(previousPartition, $"{i:D6}");
            }
            catch (RequestFailedException ex) { _logger.LogWarning(ex, "[FinanceAgentRun] Could not clean superseded detail chunks."); }
        }
    }

    private static async Task HydrateAsync(TableClient table, FinanceAgentRunEntity entity)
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
        entity.RootCausesJson = fields.GetValueOrDefault("rootCausesJson");
        entity.ToolsUsed = fields.GetValueOrDefault("toolsUsed");
        entity.ProposalIds = fields.GetValueOrDefault("proposalIds");
        entity.ActionsExecuted = fields.GetValueOrDefault("actionsExecuted");
        entity.StepsJson = fields.GetValueOrDefault("stepsJson");
        entity.ToolEvidenceJson = fields.GetValueOrDefault("toolEvidenceJson");
        entity.MetricsJson = fields.GetValueOrDefault("metricsJson");
    }

    internal static List<AgentStep> ParseSteps(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<AgentStep>>(json, JsonOpts) ?? []; }
        catch { return []; }
    }
}

public record FinanceActivityPage(List<FinanceAgentRunEntity> Items, string? NextCursor);
