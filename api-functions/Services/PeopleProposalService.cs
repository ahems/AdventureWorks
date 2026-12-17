using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// CRUD for AI HR Assistant proposals in Azure Table Storage (awPeopleProposals). Proposals are created
/// by <see cref="Functions.PeopleAgentQueueTrigger"/> from validated agent output and decided by a person
/// (or, for the two auto-executable kinds in FullyAutonomous, by the trigger itself).
/// </summary>
public class PeopleProposalService
{
    internal const string TableName    = "awPeopleProposals";
    private  const string PartitionKey = "proposals";
    public   const int ListLimit       = 100;
    public   const int MaxOutcomeLength = 500;

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "pending", "approved", "rejected", "executed", "acknowledged", "failed",
    };

    private static readonly JsonSerializerOptions JsonOpts = PeopleAgentRunService.JsonOpts;

    private readonly ILogger<PeopleProposalService> _logger;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _table;

    public PeopleProposalService(ILogger<PeopleProposalService> logger, WebPubSubService publisher, TableClient? table = null)
    {
        _logger = logger;
        _publisher = publisher;
        _table = table;
    }

    private TableClient GetTableClient() =>
        _table ?? new NotifyingTableClient(PeopleAgentConfigService.GetTableServiceUri(), TableName,
            new DefaultAzureCredential(), _publisher, PeopleAgentRunService.Group);

    public static PeopleProposalEntity ToEntity(string runId, PeopleRecommendation r, DateTimeOffset now)
    {
        var proposalId = Guid.NewGuid().ToString();
        return new PeopleProposalEntity
        {
            PartitionKey = PartitionKey,
            RowKey = PeopleProposalEntity.NewRowKey(proposalId),
            ProposalId = proposalId,
            RunId = runId,
            Kind = r.Kind,
            Title = r.Title,
            Rationale = r.Rationale,
            Status = "pending",
            Executable = r.Executable,
            RosterIdsJson = r.RosterIds.Count > 0 ? JsonSerializer.Serialize(r.RosterIds) : null,
            TimecardIdsJson = r.TimecardIds.Count > 0 ? JsonSerializer.Serialize(r.TimecardIds) : null,
            CandidateIdsJson = r.CandidateIds.Count > 0 ? JsonSerializer.Serialize(r.CandidateIds) : null,
            RequestId = r.RequestId,
            Decision = r.Decision,
            BusinessEntityId = r.BusinessEntityId,
            ProposedRate = r.ProposedRate is { } rate ? (double)rate : null,
            DepartmentId = r.DepartmentId,
            ShiftId = r.ShiftId,
            EstimatedCostImpactUsd = (double)r.EstimatedCostImpactUsd,
            Handoff = r.Handoff,
            CreatedAt = now,
        };
    }

    public async Task<PeopleProposalEntity> CreateAsync(string runId, PeopleRecommendation recommendation)
    {
        var entity = ToEntity(runId, recommendation, DateTimeOffset.UtcNow);
        await GetTableClient().AddEntityAsync(entity);
        _logger.LogInformation("[PeopleProposal] Created {Kind} proposal {ProposalId} for run {RunId}",
            entity.Kind, entity.ProposalId, runId);
        return entity;
    }

    /// <summary>Lists proposals newest first, optionally filtered by status ("all" or null for every status). Read-only.</summary>
    public async Task<List<PeopleProposalEntity>> ListAsync(string? status, int limit = ListLimit)
    {
        var filter = status is null or "all"
            ? TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {PartitionKey} and Status eq {status}");
        var results = new List<PeopleProposalEntity>();
        await foreach (var entity in GetTableClient().QueryAsync<PeopleProposalEntity>(filter, maxPerPage: limit))
        {
            results.Add(entity);
            if (results.Count >= limit) break;
        }
        return results;
    }

    public virtual async Task<PeopleProposalEntity?> GetProposalAsync(string proposalId)
    {
        try
        {
            await foreach (var entity in GetTableClient().QueryAsync<PeopleProposalEntity>(
                e => e.PartitionKey == PartitionKey && e.ProposalId == proposalId))
                return entity;
            return null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<List<string>> GetDecisionStatesAsync(string runId, CancellationToken ct)
    {
        var states = new List<string>();
        await foreach (var row in GetTableClient().QueryAsync<PeopleProposalEntity>(
            p => p.PartitionKey == PartitionKey && p.RunId == runId, select: ["Status"], cancellationToken: ct))
            states.Add(row.Status);
        return states;
    }

    /// <summary>
    /// Records a decision on a pending proposal with an ETag check. Returns false when another writer
    /// decided it first.
    /// </summary>
    public async Task<bool> DecideAsync(PeopleProposalEntity entity, string status, string decidedBy, string? outcome,
        bool autoExecuted = false)
    {
        entity.Status = status;
        entity.DecidedBy = decidedBy.Length > 200 ? decidedBy[..200] : decidedBy;
        entity.DecidedAt = DateTimeOffset.UtcNow;
        entity.Outcome = SafeOutcome(outcome);
        entity.AutoExecuted = autoExecuted;
        try
        {
            await GetTableClient().UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return false;
        }
        _logger.LogInformation("[PeopleProposal] {ProposalId} status → {Status}", entity.ProposalId, status);
        return true;
    }

    /// <summary>Links a proposal to the hand-off it produced (Flow C).</summary>
    public async Task SetHandoffAsync(PeopleProposalEntity entity, string handoffId, string handoffStatus)
    {
        entity.HandoffId = handoffId;
        entity.HandoffStatus = handoffStatus;
        try
        {
            await GetTableClient().UpdateEntityAsync(entity, ETag.All, TableUpdateMode.Merge);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    public static string? SafeOutcome(string? outcome)
    {
        if (outcome is null) return null;
        var safe = ManufacturingActivityEvidence.CleanText(outcome);
        return safe.Length > MaxOutcomeLength ? safe[..MaxOutcomeLength] : safe;
    }

    internal static List<T> Ids<T>(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<T>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>The PeopleProposal wire shape (spec E). <c>proposedRate</c> needs people.pay.read.</summary>
    public static object ToDto(PeopleProposalEntity p, bool includePay = false) => new
    {
        proposalId = p.ProposalId,
        runId = p.RunId,
        kind = p.Kind,
        title = p.Title,
        rationale = p.Rationale,
        status = p.Status,
        executable = p.Executable,
        rosterIds = Ids<long>(p.RosterIdsJson),
        timecardIds = Ids<long>(p.TimecardIdsJson),
        requestId = p.RequestId,
        decision = p.Decision,
        businessEntityId = p.BusinessEntityId,
        proposedRate = includePay && p.ProposedRate is { } rate ? Math.Round((decimal)rate, 4) : (decimal?)null,
        departmentId = p.DepartmentId,
        shiftId = p.ShiftId,
        candidateIds = Ids<int>(p.CandidateIdsJson),
        estimatedCostImpactUsd = Math.Round((decimal)(p.EstimatedCostImpactUsd ?? 0), 2),
        handoff = p.Handoff,
        handoffId = p.HandoffId,
        handoffStatus = p.HandoffStatus,
        createdAt = p.CreatedAt,
        decidedBy = p.DecidedBy,
        decidedAt = p.DecidedAt,
        outcome = p.Outcome,
        autoExecuted = p.AutoExecuted,
    };
}
