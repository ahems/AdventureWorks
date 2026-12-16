using System.Net;
using ApiFunctions.Auth;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// AI Finance Manager proposals. Executable proposals are executed in-process through
/// <see cref="FinanceActionService"/> (the single finance action path) as the approving user, with
/// the proposal ID recorded; advisory proposals are acknowledged without execution.
///
/// GET  /api/finance/proposals?status=pending|all  – List proposals (pure read; default pending).
/// POST /api/finance/proposals/{id}/approve        – Execute (executable) or acknowledge (advisory).
/// POST /api/finance/proposals/{id}/reject         – Reject a pending proposal.
/// POST /api/finance/proposals/approve-all         – Approve every decidable pending proposal.
/// POST /api/finance/proposals/reject-all          – Reject every decidable pending proposal.
/// </summary>
public class FinanceProposalFunctions(
    ILogger<FinanceProposalFunctions> logger,
    FinanceProposalService proposals,
    FinanceActionService actions,
    WebPubSubService webPubSub,
    AgentHandoffFlows handoffs)
{
    internal const int MaxBulk = 20;

    [Function(nameof(GetFinanceProposals))]
    public async Task<HttpResponseData> GetFinanceProposals(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/proposals")] HttpRequestData req,
        FunctionContext context)
    {
        var status = req.Query["status"];
        if (status is not (null or "" or "pending" or "all"))
            return await FinanceAgentHttp.ErrorAsync(req, "status must be 'pending' or 'all'.");
        var list = await proposals.ListAsync(status != "all", DateTimeOffset.UtcNow);
        var result = new List<object>(list.Count);
        var blocked = list.Any(p => p.Handoff == AgentHandoffEntity.HrAgent)
            ? await handoffs.HrRequestBlockAsync(PeopleAgentTriggerNames.FinanceHandoff) : null;
        foreach (var proposal in list)
        {
            if (proposal.Handoff != AgentHandoffEntity.HrAgent)
            {
                result.Add(FinanceProposalService.ToDto(proposal));
                continue;
            }
            var review = proposal.HandoffId is null ? null :
                await handoffs.ReadHrOutcomeAsync(AgentHandoffEntity.FinanceAgent, proposal.ProposalId, context.CancellationToken);
            result.Add(FinanceProposalService.ToDto(proposal, review, blocked));
        }
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, result);
    }

    [Function(nameof(ApproveFinanceProposal))]
    public async Task<HttpResponseData> ApproveFinanceProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/proposals/{id}/approve")] HttpRequestData req,
        FunctionContext context, string id)
        => await DecideOneAsync(req, id, approve: true, FinanceFunctions.ActorFor(FunctionUser.Current(context)));

    [Function(nameof(RejectFinanceProposal))]
    public async Task<HttpResponseData> RejectFinanceProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/proposals/{id}/reject")] HttpRequestData req,
        FunctionContext context, string id)
        => await DecideOneAsync(req, id, approve: false, FinanceFunctions.ActorFor(FunctionUser.Current(context)));

    [Function(nameof(ApproveAllFinanceProposals))]
    public async Task<HttpResponseData> ApproveAllFinanceProposals(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/proposals/approve-all")] HttpRequestData req,
        FunctionContext context)
    {
        var actor = FinanceFunctions.ActorFor(FunctionUser.Current(context));
        int executed = 0, acknowledged = 0, failed = 0;
        var errors = new List<string>();
        foreach (var p in (await proposals.ListDecidablePendingAsync(DateTimeOffset.UtcNow)).Take(MaxBulk))
        {
            var outcome = await ApproveAsync(p, actor);
            switch (outcome.Status)
            {
                case "executed": executed++; break;
                case "acknowledged": acknowledged++; break;
                case "failed":
                    failed++;
                    errors.Add($"{p.Title}: {outcome.Error}");
                    break;
            }
        }
        await PublishDecidedAsync(null, "bulk");
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new { executed, acknowledged, failed, errors });
    }

    [Function(nameof(RejectAllFinanceProposals))]
    public async Task<HttpResponseData> RejectAllFinanceProposals(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/proposals/reject-all")] HttpRequestData req,
        FunctionContext context)
    {
        var actor = FinanceFunctions.ActorFor(FunctionUser.Current(context));
        var rejected = 0;
        foreach (var p in await proposals.ListDecidablePendingAsync(DateTimeOffset.UtcNow))
            if (await proposals.DecideAsync(p, "rejected", actor, "Rejected by a finance user."))
                rejected++;
        await PublishDecidedAsync(null, "bulk");
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new { rejected });
    }

    private async Task<HttpResponseData> DecideOneAsync(HttpRequestData req, string id, bool approve, string actor)
    {
        if (!Guid.TryParse(id, out _))
            return await FinanceAgentHttp.ErrorAsync(req, "Proposal ID must be a GUID.");
        var proposal = await proposals.GetProposalAsync(id);
        if (proposal is null)
            return await FinanceAgentHttp.ErrorAsync(req, $"Proposal {id} not found.", HttpStatusCode.NotFound);

        if (proposal.Status != "pending")
            // Idempotent: double-clicks and retries report the existing decision.
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new
            {
                proposal = FinanceProposalService.ToDto(proposal),
                note = $"Proposal was already {proposal.Status}.",
            });

        if (proposal.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            if (await proposals.DecideAsync(proposal, "expired", "expired", "Expired without a decision."))
                await PublishDecidedAsync(proposal.ProposalId, proposal.Status);
            return await FinanceAgentHttp.ErrorAsync(req, "Proposal has expired.", HttpStatusCode.Conflict);
        }

        if (!approve)
        {
            if (!await proposals.DecideAsync(proposal, "rejected", actor, "Rejected by a finance user."))
                return await ConflictAsync(req, id);
            await PublishDecidedAsync(proposal.ProposalId, proposal.Status);
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new { proposal = FinanceProposalService.ToDto(proposal) });
        }

        var outcome = await ApproveAsync(proposal, actor);
        if (!outcome.Recorded)
            return await ConflictAsync(req, id);
        await PublishDecidedAsync(proposal.ProposalId, proposal.Status);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, new
        {
            proposal = FinanceProposalService.ToDto(proposal),
            result = outcome.Result,
            error = outcome.Error,
        });
    }

    private async Task<HttpResponseData> ConflictAsync(HttpRequestData req, string id)
    {
        var current = await proposals.GetProposalAsync(id);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.Conflict, new
        {
            error = "Proposal was decided by another request.",
            proposal = current is null ? null : FinanceProposalService.ToDto(current),
        });
    }

    private sealed record ApprovalOutcome(string Status, bool Recorded, FinanceActionResult? Result, string? Error);

    /// <summary>
    /// Executes an executable proposal (finance actions are idempotent, so a lost ETag race after
    /// execution cannot apply a change twice) or acknowledges an advisory one.
    /// </summary>
    private async Task<ApprovalOutcome> ApproveAsync(FinanceProposalEntity proposal, string actor)
    {
        if (!proposal.Executable)
        {
            var acknowledged = await proposals.DecideAsync(proposal, "acknowledged", actor,
                proposal.Handoff is { } handoff ? $"Acknowledged; hand off to {handoff}." : "Acknowledged.");
            return new("acknowledged", acknowledged, null, null);
        }

        try
        {
            var result = await FinanceProposalValidator.ExecuteAsync(actions, proposal, actor);
            var recorded = await proposals.DecideAsync(proposal, "executed", actor, result.Summary);
            logger.LogInformation("[FinanceProposal] {ProposalId} executed by approval.", proposal.ProposalId);
            return new("executed", recorded, result, null);
        }
        catch (FinanceActionException ex)
        {
            var recorded = await proposals.DecideAsync(proposal, "failed", actor, ex.Message);
            return new("failed", recorded, null, FinanceProposalService.SafeOutcome(ex.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "[FinanceProposal] Execution failed for proposal {ProposalId}", proposal.ProposalId);
            const string error = "Finance action failed unexpectedly.";
            var recorded = await proposals.DecideAsync(proposal, "failed", actor, error);
            return new("failed", recorded, null, error);
        }
    }

    // Generic signal only: no amounts, products or stores.
    private Task PublishDecidedAsync(string? proposalId, string status) =>
        webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new { @event = "proposal-decided", proposalId, status });
}
