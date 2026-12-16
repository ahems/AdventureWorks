using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>A request to send one proposal to another agent.</summary>
public sealed record AgentHandoffRequest(
    string SourceAgent,
    string? SourceRunId,
    string SourceProposalId,
    string TargetAgent,
    string Summary,
    string CreatedBy,
    bool SourceRunIsHandoff,
    bool Automatic,
    string? WorkDate = null);

/// <summary>Result of a hand-off attempt. <see cref="Refusal"/> is set when nothing was written.</summary>
public sealed record AgentHandoffResult(AgentHandoffEntity? Handoff, bool Duplicate, string? Refusal)
{
    public bool Sent => Handoff is { Status: "sent" } && !Duplicate;
}

/// <summary>Queues the target agent's run for a hand-off; returns the run ID, or an error when the target refused.</summary>
public interface IAgentHandoffTargets
{
    Task<(string? RunId, string? Error)> QueueHrRunAsync(AgentHandoffEntity handoff, CancellationToken ct);
    Task<(string? RunId, string? Error)> QueueFinanceRunAsync(AgentHandoffEntity handoff, CancellationToken ct);
}

/// <summary>
/// Agent-to-agent hand-offs (awAgentHandoffs). One row per (sourceProposalId, targetAgent) so a second send
/// is reported as a duplicate; a run created by a hand-off (depth 1) cannot automatically send another,
/// so agents cannot ping-pong. Hand-off rows carry only the proposal summary — never PII.
/// </summary>
public class AgentHandoffService
{
    internal const string TableName = "awAgentHandoffs";
    internal const string PartitionKey = "handoffs";
    public const string DepthLimit = "depth-limit";
    public const string Invalid = "invalid";
    public const int MaxSummaryLength = 1000;

    public static readonly IReadOnlySet<string> Agents = new HashSet<string>(StringComparer.Ordinal)
    {
        AgentHandoffEntity.FinanceAgent, AgentHandoffEntity.HrAgent, AgentHandoffEntity.ManufacturingAgent,
    };

    private readonly ILogger<AgentHandoffService> _logger;
    private readonly WebPubSubService? _publisher;
    private readonly IAgentHandoffTargets _targets;
    private readonly TableClient? _table;

    public AgentHandoffService(ILogger<AgentHandoffService> logger, WebPubSubService? publisher,
        IAgentHandoffTargets targets, TableClient? table = null)
    {
        _logger = logger;
        _publisher = publisher;
        _targets = targets;
        _table = table;
    }

    private TableClient GetTableClient() =>
        _table ?? (_publisher is null
            ? new TableClient(PeopleAgentConfigService.GetTableServiceUri(), TableName, new DefaultAzureCredential())
            : new NotifyingTableClient(PeopleAgentConfigService.GetTableServiceUri(), TableName,
                new DefaultAzureCredential(), _publisher, PeopleAgentRunService.Group));

    public static string RowKeyFor(string sourceProposalId, string targetAgent) => $"{sourceProposalId}-{targetAgent}";

    /// <summary>Hand-off depth for a new hand-off: 1 when the source run was itself created by a hand-off.</summary>
    public static int DepthFor(bool sourceRunIsHandoff) => sourceRunIsHandoff ? 1 : 0;

    /// <summary>Automatic sends are refused from a run created by a hand-off (the depth guard).</summary>
    public static bool AllowsAutomatic(bool sourceRunIsHandoff) => !sourceRunIsHandoff;

    /// <summary>
    /// Reserves the (proposal, target) row, then queues the target run. A concurrent or repeated send for
    /// the same pair returns the existing row as a duplicate; a previously failed row may be retried.
    /// </summary>
    public virtual async Task<AgentHandoffResult> SendAsync(AgentHandoffRequest request, CancellationToken ct = default)
    {
        if (!Agents.Contains(request.TargetAgent) || !Agents.Contains(request.SourceAgent) ||
            request.TargetAgent == request.SourceAgent || string.IsNullOrWhiteSpace(request.SourceProposalId) ||
            request.SourceProposalId.Length > 64 ||
            (request.SourceAgent == AgentHandoffEntity.ManufacturingAgent &&
                (request.TargetAgent != AgentHandoffEntity.HrAgent || request.Automatic || request.WorkDate is null)) ||
            request.TargetAgent == AgentHandoffEntity.ManufacturingAgent)
            return new(null, false, Invalid);
        if (request.Automatic && !AllowsAutomatic(request.SourceRunIsHandoff))
        {
            _logger.LogInformation("[AgentHandoff] Depth guard: {Proposal} is from a hand-off run; not auto-sending.",
                request.SourceProposalId);
            return new(null, false, DepthLimit);
        }

        var summary = ManufacturingActivityEvidence.CleanText(request.Summary ?? string.Empty).Trim();
        if (summary.Length > MaxSummaryLength) summary = summary[..MaxSummaryLength];
        var table = GetTableClient();
        var entity = new AgentHandoffEntity
        {
            PartitionKey = PartitionKey,
            RowKey = RowKeyFor(request.SourceProposalId, request.TargetAgent),
            HandoffId = Guid.NewGuid().ToString(),
            SourceAgent = request.SourceAgent,
            SourceRunId = request.SourceRunId,
            SourceProposalId = request.SourceProposalId,
            TargetAgent = request.TargetAgent,
            Status = "sent",
            Depth = DepthFor(request.SourceRunIsHandoff),
            Summary = summary,
            CreatedBy = request.CreatedBy.Length > 200 ? request.CreatedBy[..200] : request.CreatedBy,
            CreatedAt = DateTimeOffset.UtcNow,
            Automatic = request.Automatic,
            WorkDate = request.WorkDate,
        };

        try
        {
            await table.AddEntityAsync(entity, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            var existing = (await table.GetEntityAsync<AgentHandoffEntity>(PartitionKey, entity.RowKey, cancellationToken: ct)).Value;
            if (existing.Status != "failed") return new(existing, true, null);
            // A failed hand-off may be retried; take it over with the ETag so two retries cannot both send.
            existing.Status = "sent";
            existing.Error = null;
            existing.TargetRunId = null;
            existing.Summary = summary;
            existing.CreatedBy = entity.CreatedBy;
            existing.CreatedAt = entity.CreatedAt;
            existing.Automatic = entity.Automatic;
            try
            {
                await table.UpdateEntityAsync(existing, existing.ETag, TableUpdateMode.Replace, ct);
            }
            catch (RequestFailedException retry) when (retry.Status == 412)
            {
                return new((await table.GetEntityAsync<AgentHandoffEntity>(PartitionKey, entity.RowKey, cancellationToken: ct)).Value,
                    true, null);
            }
            entity = existing;
        }

        (string? RunId, string? Error) queued;
        try
        {
            queued = request.TargetAgent == AgentHandoffEntity.HrAgent
                ? await _targets.QueueHrRunAsync(entity, ct)
                : await _targets.QueueFinanceRunAsync(entity, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[AgentHandoff] Could not queue {Target} run for {HandoffId}.", request.TargetAgent, entity.HandoffId);
            queued = (null, "The target agent could not be queued.");
        }

        if (queued.RunId is { } runId)
        {
            entity.TargetRunId = runId;
        }
        else
        {
            entity.Status = "failed";
            entity.Error = queued.Error ?? "The target agent did not queue a run.";
        }
        if (entity.TargetRunId is { } targetRunId)
            await table.UpdateEntityAsync(new TableEntity(PartitionKey, entity.RowKey) { ["TargetRunId"] = targetRunId },
                ETag.All, TableUpdateMode.Merge, ct);
        else
            await table.UpdateEntityAsync(entity, ETag.All, TableUpdateMode.Replace, ct);
        if (entity.SourceAgent == AgentHandoffEntity.ManufacturingAgent)
            await PublishSourceChangedAsync(entity.SourceAgent);
        _logger.LogInformation("[AgentHandoff] {Source} → {Target} for {Proposal}: {Status}.",
            request.SourceAgent, request.TargetAgent, request.SourceProposalId, entity.Status);
        return new(entity, false, null);
    }

    public async Task<AgentHandoffEntity?> GetHrRequestAsync(string sourceAgent, string sourceId, CancellationToken ct = default)
    {
        var result = await GetTableClient().GetEntityIfExistsAsync<AgentHandoffEntity>(
            PartitionKey, RowKeyFor(sourceId, AgentHandoffEntity.HrAgent), cancellationToken: ct);
        return result.HasValue && result.Value!.SourceAgent == sourceAgent ? result.Value : null;
    }

    public async Task PublishSourceChangedAsync(string sourceAgent)
    {
        if (_publisher is null) return;
        if (sourceAgent == AgentHandoffEntity.FinanceAgent)
            await _publisher.SendToGroupAsync("finance-agent", new { @event = "hr-review-changed" });
        if (sourceAgent == AgentHandoffEntity.ManufacturingAgent)
            await _publisher.SendToGroupAsync("manufacturing-ops", new { @event = "hr-review-changed" });
    }

    public virtual async Task<AgentHandoffEntity?> GetAsync(string handoffId, CancellationToken ct = default)
    {
        await foreach (var entity in GetTableClient().QueryAsync<AgentHandoffEntity>(
            e => e.PartitionKey == PartitionKey && e.HandoffId == handoffId, cancellationToken: ct))
            return entity;
        return null;
    }

    /// <summary>Marks a hand-off completed or failed when its target run finishes. Best effort.</summary>
    public virtual async Task CompleteAsync(string handoffId, bool succeeded, string? error = null, CancellationToken ct = default)
    {
        try
        {
            var entity = await GetAsync(handoffId, ct);
            if (entity is null || entity.Status is "completed") return;
            var patch = new TableEntity(PartitionKey, entity.RowKey) { ["Status"] = succeeded ? "completed" : "failed" };
            if (!succeeded && error is not null) patch["Error"] = error.Length > 300 ? error[..300] : error;
            await GetTableClient().UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge, ct);
            await PublishSourceChangedAsync(entity.SourceAgent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[AgentHandoff] Could not record completion of {HandoffId}.", handoffId);
        }
    }

    public async Task<List<AgentHandoffEntity>> ListAsync(int limit = 100, CancellationToken ct = default)
    {
        var results = new List<AgentHandoffEntity>();
        await foreach (var entity in GetTableClient().QueryAsync<AgentHandoffEntity>(
            e => e.PartitionKey == PartitionKey, cancellationToken: ct))
            results.Add(entity);
        return results.OrderByDescending(h => h.CreatedAt).Take(limit).ToList();
    }

    /// <summary>The AgentHandoff wire shape (spec E).</summary>
    public static object ToDto(AgentHandoffEntity h) => new
    {
        handoffId = h.HandoffId,
        sourceAgent = h.SourceAgent,
        sourceRunId = h.SourceRunId,
        sourceProposalId = h.SourceProposalId,
        targetAgent = h.TargetAgent,
        targetRunId = h.TargetRunId,
        status = h.Status,
        depth = h.Depth,
        automatic = h.Automatic,
        summary = h.Summary,
        createdBy = h.CreatedBy,
        createdAt = h.CreatedAt,
        error = h.Error,
    };
}
