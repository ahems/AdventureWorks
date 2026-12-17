using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Queues;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Manages AI HR Assistant run records, queueing and queue-depth metrics (awPeopleAgentRuns,
/// people-agent-queue). Mirrors <see cref="FinanceAgentRunService"/>:
///   queued → running → completed | deferred → … → completed | failed
/// </summary>
public class PeopleAgentRunService
{
    internal const string TableName    = "awPeopleAgentRuns";
    internal const string QueueName    = "people-agent-queue";
    internal const string PoisonSuffix = "-poison";
    internal const string Group        = "people-agent";
    private  const string PartitionKey = "runs";
    public const int DetailChunkSize = ManufacturingAgentRunService.DetailChunkSize;

    internal static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    /// <summary>The only payload ever published to the people-agent group (spec B: no IDs, no values).</summary>
    public static readonly object ChangedEvent = new { @event = "people-agent-changed" };

    private readonly ILogger<PeopleAgentRunService> _logger;
    private readonly string _tableServiceUri;
    private readonly string _queueServiceUri;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _storageTable;

    public PeopleAgentRunService(
        ILogger<PeopleAgentRunService> logger,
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
            new Uri(_tableServiceUri), TableName, new DefaultAzureCredential(), _publisher, Group);

    private QueueServiceClient GetQueueService(bool base64 = false) =>
        base64
            ? new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential(),
                new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 })
            : new QueueServiceClient(new Uri(_queueServiceUri), new DefaultAzureCredential());

    /// <summary>Publishes the generic people-agent change signal; never throws.</summary>
    public Task PublishChangedAsync() => _publisher.SendToGroupAsync(Group, ChangedEvent);

    // ── Run lifecycle ─────────────────────────────────────────────────────────

    /// <summary>Creates a run record in <c>queued</c> state. Returns the new RunId.</summary>
    public virtual async Task<string> CreateRunAsync(string trigger, PeopleAgentMode mode, string? requestedBy,
        string? from = null, string? to = null, int? locationId = null, string? sourceHandoffId = null)
    {
        var runId = Guid.NewGuid().ToString();
        var entity = new PeopleAgentRunEntity
        {
            PartitionKey    = PartitionKey,
            RowKey          = PeopleAgentRunEntity.NewRowKey(runId),
            RunId           = runId,
            Trigger         = trigger,
            Mode            = (int)mode,
            Status          = "queued",
            RequestedBy     = requestedBy is { Length: > 200 } ? requestedBy[..200] : requestedBy,
            CreatedAt       = DateTimeOffset.UtcNow,
            FromDate        = from,
            ToDate          = to,
            LocationId      = locationId,
            SourceHandoffId = sourceHandoffId,
        };
        await GetTableClient().AddEntityAsync(entity);
        _logger.LogInformation("[PeopleAgentRun] Created run {RunId} ({Trigger})", runId, trigger);
        return runId;
    }

    /// <summary>Sends the run to people-agent-queue for the queue trigger to process.</summary>
    public virtual Task EnqueueAsync(PeopleAgentQueueMessage message, TimeSpan? visibilityTimeout = null)
    {
        var payload = JsonSerializer.Serialize(message, JsonOpts);
        return GetQueueService(base64: true).GetQueueClient(QueueName)
            .SendObservedMessageAsync(BinaryData.FromString(payload), visibilityTimeout: visibilityTimeout);
    }

    /// <summary>True when a run is queued, running or deferred within the last 24 hours.</summary>
    public virtual async Task<bool> HasActiveRunAsync()
    {
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {PartitionKey} and CreatedAt ge {since} and (Status eq {"queued"} or Status eq {"running"} or Status eq {"deferred"})");
        await foreach (var _ in GetTableClient().QueryAsync<TableEntity>(filter, maxPerPage: 1, select: ["RowKey"]))
            return true;
        return false;
    }

    public Task StartRunAsync(string runId, PeopleAgentMode? mode = null)
        => PatchRunAsync(runId, e =>
        {
            e.Status    = "running";
            if (mode.HasValue) e.Mode = (int)mode.Value;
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

    /// <summary>Transitions a run to completed with its validated findings.</summary>
    public Task CompleteRunAsync(string runId, PeopleAgentResult result, IEnumerable<string> proposalIds)
        => PatchRunAsync(runId, e =>
        {
            e.Status      = "completed";
            e.CompletedAt = DateTimeOffset.UtcNow;
            e.LastError   = null;
            e.WaitingForModelCapacity = false;
            e.Summary     = ManufacturingActivityEvidence.CleanText(result.Summary);
            e.FindingsJson = result.Findings.Count > 0 ? JsonSerializer.Serialize(result.Findings, JsonOpts) : null;
            e.HumanAttentionJson = result.HumanAttention.Count > 0 ? JsonSerializer.Serialize(result.HumanAttention, JsonOpts) : null;
            e.RecommendedHandoffsJson = result.Handoffs.Count > 0 ? JsonSerializer.Serialize(result.Handoffs, JsonOpts) : null;
            e.ProposalIds = JsonSerializer.Serialize(proposalIds);
            e.ToolEvidenceJson = result.ToolEvidenceJson ?? e.ToolEvidenceJson;
            if (result.MetricsJson != null) SetMetrics(e, result.MetricsJson);
        });

    /// <summary>Completes a run without analysis (e.g. the assistant was disabled after queueing).</summary>
    public Task SkipRunAsync(string runId, string summary)
        => PatchRunAsync(runId, e =>
        {
            e.Status = "completed";
            e.CompletedAt = DateTimeOffset.UtcNow;
            e.Summary = summary;
        });

    public Task RecordEvidenceAsync(string runId, string toolEvidenceJson, string metricsJson) =>
        PatchRunAsync(runId, e =>
        {
            e.ToolEvidenceJson = toolEvidenceJson;
            SetMetrics(e, metricsJson);
        });

    public Task SetHandoffAsync(string runId, string handoffId) =>
        PatchRunAsync(runId, e => e.HandoffId = handoffId);

    public Task RetryRunAsync(string runId, int newRetryCount, DateTimeOffset retryAfter, string error)
        => PatchRunAsync(runId, e =>
        {
            e.Status        = "deferred";
            e.RetryCount    = newRetryCount;
            e.RetryAfterUtc = retryAfter;
            e.LastError     = SafeError(error);
            e.WaitingForModelCapacity = false;
        });

    public Task WaitForModelCapacityAsync(string runId, DateTimeOffset retryAfter, string reason)
        => PatchRunAsync(runId, e =>
        {
            e.Status        = "deferred";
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

    public async Task<List<PeopleAgentRunEntity>> ListRecentAsync(int limit = 20)
    {
        var table   = GetTableClient();
        var results = new List<PeopleAgentRunEntity>();
        await foreach (var entity in table.QueryAsync<PeopleAgentRunEntity>(e => e.PartitionKey == PartitionKey, maxPerPage: limit))
        {
            await HydrateAsync(table, entity);
            results.Add(entity);
            if (results.Count >= limit) break;
        }
        return results;
    }

    public virtual async Task<PeopleAgentRunEntity?> GetRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        var table = GetTableClient();
        await foreach (var entity in table.QueryAsync<PeopleAgentRunEntity>(
            e => e.PartitionKey == PartitionKey && e.RunId == runId, cancellationToken: cancellationToken))
        {
            await HydrateAsync(table, entity);
            return entity;
        }
        return null;
    }

    public static void SetMetrics(PeopleAgentRunEntity entity, string? metricsJson)
    {
        entity.MetricsJson = metricsJson;
        var usage = ManufacturingAgentRunService.ReadUsage(metricsJson);
        entity.Model = usage.Model;
        entity.InputTokens = usage.InputTokens;
        entity.OutputTokens = usage.OutputTokens;
        entity.CachedTokens = usage.CachedTokens;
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
        catch (Exception ex) { _logger.LogWarning(ex, "[PeopleAgentRun] Could not read main queue depth."); }
        try { poisonDepth = (await poisonQueue.GetPropertiesAsync()).Value.ApproximateMessagesCount; }
        catch (Exception ex) { _logger.LogWarning(ex, "[PeopleAgentRun] Could not read poison queue depth."); }

        var table = GetTableClient();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-10);
        int completedRecent = 0;
        double totalElapsedSec = 0;
        DateTimeOffset? lastCompletedAt = null;
        await foreach (var e in table.QueryAsync<PeopleAgentRunEntity>(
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
        await foreach (var _ in table.QueryAsync<PeopleAgentRunEntity>(
            r => r.PartitionKey == PartitionKey && r.Status == "running"))
        {
            isProcessing = true;
            break;
        }

        double? estimatedDrainMinutes = null;
        if (completedRecent > 0)
        {
            var throughputPerMin = 60.0 / Math.Max(totalElapsedSec / completedRecent, 1);
            estimatedDrainMinutes = pending > 0 ? Math.Round(pending / throughputPerMin, 1) : 0;
        }
        return new ManufacturingAgentQueueStatus(pending, poisonDepth, isProcessing, lastCompletedAt, estimatedDrainMinutes);
    }

    /// <summary>Clears the queue and cancels the queued or deferred runs it held, so they stop blocking new runs.</summary>
    public async Task<int> ClearQueueAsync(Func<string, Task>? onHandoffCancelled = null)
    {
        await GetQueueService().GetQueueClient(QueueName).ClearMessagesAsync();
        var waiting = new List<PeopleAgentRunEntity>();
        await foreach (var e in GetTableClient().QueryAsync<PeopleAgentRunEntity>(TableClient.CreateQueryFilter(
            $"PartitionKey eq {PartitionKey} and (Status eq {"queued"} or Status eq {"deferred"})"), select: ["RunId", "SourceHandoffId"]))
            waiting.Add(e);
        foreach (var run in waiting)
        {
            await FailRunAsync(run.RunId, "Cancelled: the queue was cleared.");
            if (run.SourceHandoffId is { } handoffId && onHandoffCancelled is not null)
                await onHandoffCancelled(handoffId);
        }
        _logger.LogInformation("[PeopleAgentRun] Agent queue cleared; {Count} waiting run(s) cancelled.", waiting.Count);
        return waiting.Count;
    }

    public async Task ClearPoisonQueueAsync()
    {
        await GetQueueService().GetQueueClient(QueueName + PoisonSuffix).ClearMessagesAsync();
        _logger.LogInformation("[PeopleAgentRun] Agent poison queue cleared.");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string SafeError(string error)
    {
        var safe = ManufacturingActivityEvidence.CleanText(error);
        return safe[..Math.Min(safe.Length, 500)];
    }

    private async Task PatchRunAsync(string runId, Action<PeopleAgentRunEntity> patch)
    {
        var entity = await GetRunAsync(runId);
        if (entity == null)
        {
            _logger.LogWarning("[PeopleAgentRun] Run {RunId} not found for patch.", runId);
            return;
        }

        patch(entity);
        var table = GetTableClient();
        var previousPartition = entity.DetailPartitionKey;
        var previousCount = entity.DetailChunkCount;
        var details = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["summary"] = entity.Summary,
            ["findingsJson"] = entity.FindingsJson,
            ["humanAttentionJson"] = entity.HumanAttentionJson,
            ["recommendedHandoffsJson"] = entity.RecommendedHandoffsJson,
            ["proposalIds"] = entity.ProposalIds,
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
            entity.Summary = entity.FindingsJson = entity.HumanAttentionJson = entity.RecommendedHandoffsJson =
                entity.ProposalIds = entity.StepsJson = entity.ToolEvidenceJson = entity.MetricsJson = null;
        }
        await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        if (previousPartition != null)
        {
            try
            {
                for (var i = 0; i < previousCount; i++)
                    await table.DeleteEntityAsync(previousPartition, $"{i:D6}");
            }
            catch (RequestFailedException ex) { _logger.LogWarning(ex, "[PeopleAgentRun] Could not clean superseded detail chunks."); }
        }
    }

    private static async Task HydrateAsync(TableClient table, PeopleAgentRunEntity entity)
    {
        if (entity.DetailPartitionKey == null || entity.DetailChunkCount == 0) return;
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < entity.DetailChunkCount; i++)
        {
            var chunk = await table.GetEntityAsync<TableEntity>(entity.DetailPartitionKey, $"{i:D6}");
            text.Append(chunk.Value.GetString("Text"));
        }
        var fields = JsonSerializer.Deserialize<Dictionary<string, string?>>(text.ToString())!;
        entity.Summary = fields.GetValueOrDefault("summary");
        entity.FindingsJson = fields.GetValueOrDefault("findingsJson");
        entity.HumanAttentionJson = fields.GetValueOrDefault("humanAttentionJson");
        entity.RecommendedHandoffsJson = fields.GetValueOrDefault("recommendedHandoffsJson");
        entity.ProposalIds = fields.GetValueOrDefault("proposalIds");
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

    /// <summary>The PeopleAgentRun wire shape (spec E).</summary>
    public static object ToDto(PeopleAgentRunEntity r) => new
    {
        runId = r.RunId,
        trigger = r.Trigger,
        mode = Enum.IsDefined(typeof(PeopleAgentMode), r.Mode) ? ((PeopleAgentMode)r.Mode).ToString() : null,
        status = r.Status,
        requestedBy = r.RequestedBy,
        createdAt = r.CreatedAt,
        startedAt = r.StartedAt,
        completedAt = r.CompletedAt,
        from = r.FromDate,
        to = r.ToDate,
        locationId = r.LocationId,
        summary = r.Summary,
        findings = Deserialize<List<string>>(r.FindingsJson) ?? [],
        humanAttention = Deserialize<List<PeopleAttentionItem>>(r.HumanAttentionJson) ?? [],
        recommendedHandoffs = Deserialize<List<PeopleRecommendedHandoff>>(r.RecommendedHandoffsJson) ?? [],
        proposalIds = Deserialize<List<string>>(r.ProposalIds) ?? [],
        handoffId = r.HandoffId,
        sourceHandoffId = r.SourceHandoffId,
        error = r.LastError,
        retryCount = r.RetryCount,
        retryAfterUtc = r.RetryAfterUtc,
        waitingForModelCapacity = r.WaitingForModelCapacity,
        model = r.Model,
        inputTokens = r.InputTokens,
        outputTokens = r.OutputTokens,
        steps = ParseSteps(r.StepsJson).Select(s => new
        {
            at = s.StartedAt,
            kind = s.Key,
            text = ManufacturingActivityEvidence.CleanText(s.Label),
            completedAt = s.CompletedAt,
        }),
        toolEvidence = Deserialize<JsonElement?>(r.ToolEvidenceJson),
    };

    private static T? Deserialize<T>(string? json)
    {
        if (string.IsNullOrEmpty(json)) return default;
        try { return JsonSerializer.Deserialize<T>(json, JsonOpts); }
        catch (JsonException) { return default; }
    }
}
