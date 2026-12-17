using Microsoft.Extensions.Logging;
using api_functions.Functions;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>Queues the target agent's run for a hand-off through the existing agent triggers.</summary>
public sealed class AgentHandoffTargets(
    PeopleAgentTrigger people,
    IFinanceAgentTrigger finance,
    FinanceAgentConfigService financeConfig,
    WebPubSubService webPubSub) : IAgentHandoffTargets
{
    public async Task<(string? RunId, string? Error)> QueueHrRunAsync(AgentHandoffEntity handoff, CancellationToken ct)
    {
        var manufacturing = handoff.SourceAgent == AgentHandoffEntity.ManufacturingAgent;
        var trigger = manufacturing ? PeopleAgentTriggerNames.ManufacturingHandoff : PeopleAgentTriggerNames.FinanceHandoff;
        var result = await people.QueueAsync(new PeopleRunRequest(trigger, handoff.CreatedBy,
            From: handoff.WorkDate, To: handoff.WorkDate, SourceHandoffId: handoff.HandoffId,
            HandoffSummary: handoff.Summary, AutomaticHandoff: handoff.Automatic != false), ct);
        return result.Queued ? (result.RunId, null) : (null, result.Refusal switch
        {
            PeopleAgentTrigger.Disabled => "The AI HR Assistant is disabled.",
            PeopleAgentTrigger.TriggerOff => "HR is not accepting this type of request.",
            PeopleAgentTrigger.Budget => "The AI HR Assistant has reached its daily run limit.",
            _ => $"The AI HR Assistant did not queue a run ({result.Refusal}).",
        });
    }

    public async Task<(string? RunId, string? Error)> QueueFinanceRunAsync(AgentHandoffEntity handoff, CancellationToken ct)
    {
        var config = await financeConfig.GetConfigAsync();
        if (config.Mode == FinanceAgentMode.Off) return (null, "The AI Finance Manager is Off.");
        var runId = await finance.QueueHandoffReviewAsync(config with { Mode = FinanceAgentQueueTrigger.HandoffMode(config.Mode) },
            handoff.HandoffId, handoff.Summary, ct);
        await webPubSub.SendToGroupAsync(FinanceAgentQueueTriggerGroup, new { @event = "run-queued", runId, trigger = "hr-handoff" });
        return (runId, null);
    }

    private const string FinanceAgentQueueTriggerGroup = "finance-agent";
}

/// <summary>Outcome of a hand-off route: the hand-off, or an HTTP-style error.</summary>
public sealed record HandoffSendOutcome(AgentHandoffEntity? Handoff, int Status, string? Error);

/// <summary>
/// The Finance ↔ HR hand-off flows. Flow A: a finance proposal for "hr-agent" is sent to the AI HR
/// Assistant automatically (when People accepts finance hand-offs) or manually. Flow C: a person sends
/// an HR proposal to the AI Finance Manager. Source proposals record the hand-off ID and status.
/// </summary>
public class AgentHandoffFlows(
    AgentHandoffService handoffs,
    PeopleAgentConfigService peopleConfig,
    PeopleAgentRunService peopleRuns,
    PeopleProposalService peopleProposals,
    FinanceAgentConfigService financeConfig,
    FinanceAgentRunService financeRuns,
    FinanceProposalService financeProposals,
    ILogger<AgentHandoffFlows> logger)
{
    /// <summary>Flow A (automatic): runs after a finance run creates its proposals. Never throws.</summary>
    public virtual async Task AutoSendFinanceProposalsAsync(string runId, bool runIsHandoff,
        IReadOnlyList<FinanceProposalEntity> proposals)
    {
        var candidates = proposals.Where(p => p.Handoff == AgentHandoffEntity.HrAgent).ToList();
        if (candidates.Count == 0) return;
        try
        {
            if (await HrRequestBlockAsync(PeopleAgentTriggerNames.FinanceHandoff, automatic: true) is not null) return;
            foreach (var proposal in candidates)
            {
                var result = await handoffs.SendAsync(new AgentHandoffRequest(AgentHandoffEntity.FinanceAgent, runId,
                    proposal.ProposalId, AgentHandoffEntity.HrAgent, SummaryOf(proposal.Title, proposal.Rationale),
                    "finance-agent", runIsHandoff, Automatic: true));
                if (result.Handoff is { } h)
                    await financeProposals.SetHandoffAsync(proposal, h.HandoffId, h.Status, h.TargetRunId);
            }
        }
        catch (Exception ex)
        {
            BackgroundWorkTelemetry.Outcome("partial");
            logger.LogWarning(ex, "[AgentHandoff] Automatic finance hand-off failed for run {RunId}.", runId);
        }
    }

    /// <summary>Flow A (manual): POST finance/proposals/{id}/handoff.</summary>
    public virtual async Task<HandoffSendOutcome> SendFinanceProposalAsync(string proposalId, string actor)
    {
        var proposal = await financeProposals.GetProposalAsync(proposalId);
        if (proposal is null) return new(null, 404, "Proposal not found.");
        if (proposal.Handoff != AgentHandoffEntity.HrAgent)
            return new(null, 409, "This Finance proposal is not marked for HR review.");
        if (await HrRequestBlockAsync(PeopleAgentTriggerNames.FinanceHandoff) is { } blocked)
            return new(null, 409, blocked);
        var run = proposal.RunId is null ? null : await financeRuns.GetRunAsync(proposal.RunId);
        var result = await handoffs.SendAsync(new AgentHandoffRequest(AgentHandoffEntity.FinanceAgent, proposal.RunId,
            proposal.ProposalId, AgentHandoffEntity.HrAgent, SummaryOf(proposal.Title, proposal.Rationale), actor,
            run?.SourceHandoffId is not null, Automatic: false));
        return await FinishAsync(result, h => financeProposals.SetHandoffAsync(proposal, h.HandoffId, h.Status, h.TargetRunId));
    }

    public async Task<string?> HrRequestBlockAsync(string trigger, bool automatic = false)
    {
        var config = await peopleConfig.GetConfigAsync();
        return !config.Enabled ? "The AI HR Assistant is disabled." :
            !config.AllowsHandoff(trigger, automatic) ? "HR is not accepting this type of request." : null;
    }

    public static string ManufacturingRequestId(string date) => $"manufacturing-roster-{date}";

    public async Task<HandoffSendOutcome> SendManufacturingRequestAsync(string date, string actor, CancellationToken ct)
    {
        if (await HrRequestBlockAsync(PeopleAgentTriggerNames.ManufacturingHandoff) is { } blocked)
            return new(null, 409, blocked);
        var result = await handoffs.SendAsync(new AgentHandoffRequest(AgentHandoffEntity.ManufacturingAgent, null,
            ManufacturingRequestId(date), AgentHandoffEntity.HrAgent,
            "Manufacturing requested a review of published shop-floor staffing gaps for this date.",
            actor, false, Automatic: false, WorkDate: date), ct);
        return await FinishAsync(result, _ => Task.CompletedTask);
    }

    public async Task<HrReviewOutcome?> ReadHrOutcomeAsync(string sourceAgent, string sourceId, CancellationToken ct = default)
    {
        var handoff = await handoffs.GetHrRequestAsync(sourceAgent, sourceId, ct);
        if (handoff is null) return null;
        if (handoff.Status != "completed" || handoff.TargetRunId is not { } runId)
            return new(handoff.Status, handoff.Automatic, null, null, null, null);
        var states = await peopleProposals.GetDecisionStatesAsync(runId, ct);
        return HrReviewOutcome.Completed(handoff.Automatic, states);
    }

    public async Task PublishHrDecisionAsync(string? runId)
    {
        if (runId is null) return;
        var run = await peopleRuns.GetRunAsync(runId);
        if (run?.SourceHandoffId is not { } handoffId) return;
        var handoff = await handoffs.GetAsync(handoffId);
        if (handoff is not null) await handoffs.PublishSourceChangedAsync(handoff.SourceAgent);
    }

    /// <summary>Flow C: POST people/proposals/{id}/handoff queues an hr-handoff review by the AI Finance Manager.</summary>
    public virtual async Task<HandoffSendOutcome> SendPeopleProposalAsync(string proposalId, string actor)
    {
        var proposal = await peopleProposals.GetProposalAsync(proposalId);
        if (proposal is null) return new(null, 404, "Proposal not found.");
        if ((await financeConfig.GetConfigAsync()).Mode == FinanceAgentMode.Off)
            return new(null, 409, "The AI Finance Manager is Off. Choose a mode before sending a hand-off.");
        var run = proposal.RunId is null ? null : await peopleRuns.GetRunAsync(proposal.RunId);
        var result = await handoffs.SendAsync(new AgentHandoffRequest(AgentHandoffEntity.HrAgent, proposal.RunId,
            proposal.ProposalId, AgentHandoffEntity.FinanceAgent, SummaryOf(proposal.Title, proposal.Rationale), actor,
            run?.SourceHandoffId is not null, Automatic: false));
        return await FinishAsync(result, async h =>
        {
            await peopleProposals.SetHandoffAsync(proposal, h.HandoffId, h.Status);
            if (proposal.RunId is not null && !result.Duplicate) await peopleRuns.SetHandoffAsync(proposal.RunId, h.HandoffId);
        });
    }

    public virtual Task CompleteAsync(string handoffId, bool succeeded, string? error = null) =>
        handoffs.CompleteAsync(handoffId, succeeded, error);

    private static async Task<HandoffSendOutcome> FinishAsync(AgentHandoffResult result, Func<AgentHandoffEntity, Task> link)
    {
        if (result.Handoff is not { } handoff)
            return new(null, result.Refusal == AgentHandoffService.DepthLimit ? 409 : 400,
                result.Refusal == AgentHandoffService.DepthLimit
                    ? "A run created by a hand-off cannot send another hand-off automatically."
                    : "The proposal cannot be handed off.");
        if (!result.Duplicate) await link(handoff);
        if (result.Duplicate) return new(handoff, 200, null);
        return handoff.Status == "failed" ? new(handoff, 409, handoff.Error) : new(handoff, 202, null);
    }

    /// <summary>Hand-off summaries carry only the proposal's title and rationale — never PII.</summary>
    internal static string SummaryOf(string title, string? rationale) =>
        string.IsNullOrWhiteSpace(rationale) ? title : $"{title}: {rationale}";
}

// Only workflow state crosses the departmental boundary; never return target output or proposal details.
public sealed record HrReviewOutcome(string Status, bool? Automatic, int? Pending, int? Accepted, int? Rejected, int? Failed)
{
    internal static HrReviewOutcome Completed(bool? automatic, IReadOnlyList<string> states) => new("completed", automatic,
        states.Count(s => s is "pending" or "approved"),
        states.Count(s => s is "executed" or "acknowledged"),
        states.Count(s => s == "rejected"), states.Count(s => s == "failed"));
}
