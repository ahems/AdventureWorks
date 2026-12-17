using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// CRUD for AI Finance Manager proposals in Azure Table Storage (awFinanceProposals).
/// Proposals are created by <see cref="Functions.FinanceAgentQueueTrigger"/> from the hosted agent's
/// recommendedActions and decided by a person through the proposal Functions endpoints.
/// Pending proposals expire after <see cref="FinanceProposalEntity.Lifetime"/>.
/// </summary>
public class FinanceProposalService
{
    internal const string TableName    = "awFinanceProposals";
    private  const string PartitionKey = "proposals";
    public   const int ListLimit       = 100;
    public   const int MaxOutcomeLength = 500;

    private readonly ILogger<FinanceProposalService> _logger;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _table;

    public FinanceProposalService(ILogger<FinanceProposalService> logger, WebPubSubService publisher, TableClient? table = null)
    {
        _logger = logger;
        _publisher = publisher;
        _table = table;
    }

    private TableClient GetTableClient()
    {
        if (_table != null) return _table;
        var tableServiceUri = Environment.GetEnvironmentVariable("AzureWebJobsStorage__tableServiceUri");
        if (string.IsNullOrEmpty(tableServiceUri))
        {
            var accountName = Environment.GetEnvironmentVariable("AzureWebJobsStorage__accountName")
                ?? throw new InvalidOperationException("AzureWebJobsStorage__accountName is not configured.");
            tableServiceUri = $"https://{accountName}.table.core.windows.net";
        }
        return new NotifyingTableClient(new Uri(tableServiceUri), TableName, new DefaultAzureCredential(), _publisher, "finance-agent");
    }

    /// <summary>Creates a pending proposal from a validated recommendation and returns it.</summary>
    public async Task<FinanceProposalEntity> CreateAsync(string runId, FinanceRecommendation recommendation)
    {
        var proposalId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var entity = new FinanceProposalEntity
        {
            PartitionKey       = PartitionKey,
            RowKey             = FinanceProposalEntity.NewRowKey(proposalId),
            ProposalId         = proposalId,
            RunId              = runId,
            Kind               = recommendation.Kind,
            Executable         = recommendation.Executable,
            Title              = recommendation.Title,
            Rationale          = recommendation.Rationale,
            ParametersJson     = recommendation.ParametersJson,
            EstimatedImpactUsd = recommendation.EstimatedImpactUsd is { } impact ? (double)impact : null,
            Handoff            = recommendation.Handoff,
            Status             = "pending",
            CreatedAt          = now,
            ExpiresAt          = now.Add(FinanceProposalEntity.Lifetime),
        };
        await GetTableClient().AddEntityAsync(entity);
        _logger.LogInformation("[FinanceProposal] Created {Kind} proposal {ProposalId} for run {RunId}",
            entity.Kind, proposalId, runId);
        return entity;
    }

    /// <summary>
    /// Lists proposals newest first (at most <see cref="ListLimit"/>). With <paramref name="pendingOnly"/>,
    /// proposals past their expiry are hidden; the maintenance timer marks them expired. Read-only.
    /// </summary>
    public async Task<List<FinanceProposalEntity>> ListAsync(bool pendingOnly, DateTimeOffset now, int limit = ListLimit)
    {
        var filter = pendingOnly
            ? TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey} and Status eq {"pending"}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}");
        var results = new List<FinanceProposalEntity>();
        await foreach (var entity in GetTableClient().QueryAsync<FinanceProposalEntity>(filter, maxPerPage: limit))
        {
            if (pendingOnly && entity.ExpiresAt <= now) continue;
            results.Add(entity);
            if (results.Count >= limit) break;
        }
        return results;
    }

    private async Task<List<FinanceProposalEntity>> ListAllPendingAsync()
    {
        var results = new List<FinanceProposalEntity>();
        await foreach (var entity in GetTableClient().QueryAsync<FinanceProposalEntity>(
            e => e.PartitionKey == PartitionKey && e.Status == "pending"))
            results.Add(entity);
        return results;
    }

    /// <summary>Pending proposals that have not expired, newest first. For approve-all/reject-all.</summary>
    public async Task<List<FinanceProposalEntity>> ListDecidablePendingAsync(DateTimeOffset now) =>
        (await ListAllPendingAsync()).Where(p => p.ExpiresAt > now)
            .OrderBy(p => p.RowKey, StringComparer.Ordinal).ToList();

    public async Task<FinanceProposalEntity?> GetProposalAsync(string proposalId)
    {
        try
        {
            await foreach (var entity in GetTableClient().QueryAsync<FinanceProposalEntity>(
                e => e.PartitionKey == PartitionKey && e.ProposalId == proposalId))
                return entity;
            return null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// Records a final decision on a still-pending proposal with an ETag check. Returns false when
    /// another writer decided it first (the entity is left unchanged in storage).
    /// </summary>
    public async Task<bool> DecideAsync(FinanceProposalEntity entity, string status, string decidedBy, string? outcome)
    {
        entity.Status    = status;
        entity.DecidedBy = decidedBy.Length > 200 ? decidedBy[..200] : decidedBy;
        entity.DecidedAt = DateTimeOffset.UtcNow;
        entity.Outcome   = SafeOutcome(outcome);
        try
        {
            await GetTableClient().UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }
        _logger.LogInformation("[FinanceProposal] {ProposalId} status → {Status}", entity.ProposalId, status);
        return true;
    }

    /// <summary>Links a proposal to its review without overwriting concurrent Finance decisions.</summary>
    public async Task SetHandoffAsync(FinanceProposalEntity entity, string handoffId, string handoffStatus,
        string? targetRunId = null)
    {
        entity.HandoffId = handoffId;
        entity.HandoffTargetRunId = targetRunId;
        entity.HandoffStatus = handoffStatus;
        var patch = new TableEntity(entity.PartitionKey, entity.RowKey) { ["HandoffId"] = handoffId, ["HandoffStatus"] = handoffStatus };
        if (targetRunId is not null) patch["HandoffTargetRunId"] = targetRunId;
        try
        {
            await GetTableClient().UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }

    /// <summary>Marks pending proposals past their 24-hour expiry as expired. Returns how many changed.</summary>
    public async Task<int> ExpirePendingAsync(DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        var expired = 0;
        foreach (var p in (await ListAllPendingAsync()).Where(p => p.ExpiresAt <= now))
            if (await DecideAsync(p, "expired", "expired", "Expired without a decision."))
                expired++;
        if (expired > 0)
            _logger.LogInformation("[FinanceProposal] Expired {Count} pending proposal(s).", expired);
        return expired;
    }

    /// <summary>
    /// Records a Guided-mode Decision triage on a still-pending proposal. A skip verdict also
    /// rejects it. Returns false when the proposal was already decided.
    /// </summary>
    public async Task<bool> RecordDecisionAsync(FinanceProposalEntity entity, ManufacturingProposalVerdict verdict)
    {
        if (entity.Status != "pending") return false;
        entity.DecisionRecommendation = verdict.Recommendation;
        entity.DecisionConfidence     = verdict.Confidence;
        entity.DecisionRationale      = verdict.Reason;
        if (verdict.AutoReject)
        {
            entity.Status    = "rejected";
            entity.DecidedBy = "decision";
            entity.DecidedAt = DateTimeOffset.UtcNow;
            entity.Outcome   = "Skipped by Guided triage.";
        }
        try
        {
            await GetTableClient().UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }
        _logger.LogInformation("[FinanceProposal] {ProposalId} Decision triage {Recommendation} ({Reason})",
            entity.ProposalId, verdict.Recommendation, verdict.Reason);
        return true;
    }

    /// <summary>Returns the proposals created by the given runs with one bounded RowKey range scan.</summary>
    public async Task<Dictionary<string, List<FinanceProposalEntity>>> ListForRunsAsync(
        IReadOnlyCollection<(string RunId, DateTimeOffset From, DateTimeOffset To)> runs,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, List<FinanceProposalEntity>>();
        if (runs.Count == 0) return result;
        var ids = runs.Select(r => r.RunId).ToHashSet(StringComparer.Ordinal);
        var low = RowKeyPrefix(runs.Max(r => r.To).AddMinutes(1));
        var high = RowKeyPrefix(runs.Min(r => r.From).AddMinutes(-1)) + "~";
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey} and RowKey ge {low} and RowKey le {high}");
        await foreach (var p in GetTableClient().QueryAsync<FinanceProposalEntity>(filter, cancellationToken: cancellationToken))
        {
            if (p.RunId is null || !ids.Contains(p.RunId)) continue;
            if (!result.TryGetValue(p.RunId, out var list)) result[p.RunId] = list = [];
            list.Add(p);
        }
        return result;
    }

    private static string RowKeyPrefix(DateTimeOffset at) =>
        $"{(long)(DateTimeOffset.MaxValue - at).TotalMilliseconds:D20}";

    public static string? SafeOutcome(string? outcome)
    {
        if (outcome is null) return null;
        var safe = ManufacturingActivityEvidence.CleanText(outcome);
        return safe.Length > MaxOutcomeLength ? safe[..MaxOutcomeLength] : safe;
    }

    /// <summary>Public proposal projection shared by the proposals route and run history.</summary>
    public static object ToDto(FinanceProposalEntity p) => ToDto(p, null, null);

    public static object ToDto(FinanceProposalEntity p, HrReviewOutcome? review, string? reviewUnavailable) => new
    {
        proposalId = p.ProposalId,
        runId = p.RunId,
        kind = p.Kind,
        executable = p.Executable,
        title = p.Title,
        rationale = p.Rationale,
        parametersJson = p.ParametersJson,
        estimatedImpactUsd = p.EstimatedImpactUsd is { } impact ? Math.Round((decimal)impact, 2) : (decimal?)null,
        handoff = p.Handoff,
        handoffId = p.HandoffId,
        handoffTargetRunId = p.HandoffTargetRunId,
        handoffStatus = p.HandoffStatus,
        hrReview = review,
        hrReviewUnavailable = reviewUnavailable,
        status = p.Status,
        createdAt = p.CreatedAt,
        expiresAt = p.ExpiresAt,
        decidedAt = p.DecidedAt,
        decidedBy = p.DecidedBy,
        outcome = p.Outcome,
        decisionRecommendation = p.DecisionRecommendation,
        decisionConfidence = p.DecisionConfidence,
        decisionRationale = p.DecisionRationale,
    };
}
