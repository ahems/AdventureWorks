using System.Net;
using ApiFunctions.Auth;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// AI HR Assistant proposals and agent hand-offs. Executable proposals run through the HR domain services
/// as the approving user (pay_adjustment also requires people.pay.write); transfer, hiring_request and
/// advisory proposals are acknowledged only.
///
/// GET  /api/people/proposals?status=          – List proposals (pure read).
/// POST /api/people/proposals/{id}/approve     – Execute or acknowledge.
/// POST /api/people/proposals/{id}/reject      – Reject a pending proposal.
/// POST /api/people/proposals/{id}/handoff     – Send the proposal to the AI Finance Manager (Flow C).
/// POST /api/finance/proposals/{id}/handoff    – Send a finance proposal to the AI HR Assistant (Flow A).
/// GET  /api/people/handoffs                   – Agent hand-offs.
/// </summary>
public class PeopleProposalFunctions(
    ILogger<PeopleProposalFunctions> logger,
    PeopleProposalService proposals,
    IPeopleAgentActions actions,
    AgentHandoffService handoffService,
    AgentHandoffFlows handoffs,
    PeopleAgentRunService runs)
{
    [Function(nameof(GetPeopleProposals))]
    public async Task<HttpResponseData> GetPeopleProposals(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/proposals")] HttpRequestData req,
        FunctionContext context)
    {
        var status = req.Query["status"];
        if (!string.IsNullOrEmpty(status) && status != "all" && !PeopleProposalService.Statuses.Contains(status))
            return await FinanceAgentHttp.ErrorAsync(req, "status must be all, pending, approved, rejected, executed, acknowledged or failed.");
        var includePay = FunctionUser.Current(context).HasScope(FunctionScopes.PeoplePayRead);
        var list = await proposals.ListAsync(string.IsNullOrEmpty(status) ? "all" : status);
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK,
            new { items = list.Select(p => PeopleProposalService.ToDto(p, includePay)) });
    }

    [Function(nameof(ApprovePeopleProposal))]
    public async Task<HttpResponseData> ApprovePeopleProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/proposals/{id}/approve")] HttpRequestData req,
        FunctionContext context, string id)
        => await DecideAsync(req, context, id, approve: true);

    [Function(nameof(RejectPeopleProposal))]
    public async Task<HttpResponseData> RejectPeopleProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/proposals/{id}/reject")] HttpRequestData req,
        FunctionContext context, string id)
        => await DecideAsync(req, context, id, approve: false);

    [Function(nameof(HandoffPeopleProposal))]
    public async Task<HttpResponseData> HandoffPeopleProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/proposals/{id}/handoff")] HttpRequestData req,
        FunctionContext context, string id)
    {
        if (!Guid.TryParse(id, out _)) return await FinanceAgentHttp.ErrorAsync(req, "Proposal ID must be a GUID.");
        var outcome = await handoffs.SendPeopleProposalAsync(id, FinanceFunctions.ActorFor(FunctionUser.Current(context)));
        return await WriteHandoffAsync(req, outcome);
    }

    [Function(nameof(HandoffFinanceProposal))]
    public async Task<HttpResponseData> HandoffFinanceProposal(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/proposals/{id}/handoff")] HttpRequestData req,
        FunctionContext context, string id)
    {
        if (!Guid.TryParse(id, out _)) return await FinanceAgentHttp.ErrorAsync(req, "Proposal ID must be a GUID.");
        var outcome = await handoffs.SendFinanceProposalAsync(id, FinanceFunctions.ActorFor(FunctionUser.Current(context)));
        return await WriteHandoffAsync(req, outcome);
    }

    [Function(nameof(GetAgentHandoffs))]
    public async Task<HttpResponseData> GetAgentHandoffs(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/handoffs")] HttpRequestData req)
        => await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK,
            new { items = (await handoffService.ListAsync()).Select(AgentHandoffService.ToDto) });

    private static async Task<HttpResponseData> WriteHandoffAsync(HttpRequestData req, HandoffSendOutcome outcome)
    {
        if (outcome.Handoff is not { } h)
            return await FinanceAgentHttp.ErrorAsync(req, outcome.Error ?? "Hand-off refused.", (HttpStatusCode)outcome.Status);
        var body = new
        {
            handoffId = h.HandoffId,
            targetAgent = h.TargetAgent,
            targetRunId = h.TargetRunId,
            status = outcome.Status == 200 ? "duplicate" : h.Status,
            error = outcome.Error,
        };
        return await FinanceAgentHttp.WriteAsync(req, (HttpStatusCode)outcome.Status, body);
    }

    private async Task<HttpResponseData> DecideAsync(HttpRequestData req, FunctionContext context, string id, bool approve)
    {
        if (!Guid.TryParse(id, out _)) return await FinanceAgentHttp.ErrorAsync(req, "Proposal ID must be a GUID.");
        var user = FunctionUser.Current(context);
        var includePay = user.HasScope(FunctionScopes.PeoplePayRead);
        var proposal = await proposals.GetProposalAsync(id);
        if (proposal is null) return await FinanceAgentHttp.ErrorAsync(req, $"Proposal {id} not found.", HttpStatusCode.NotFound);

        if (proposal.Status != "pending")
            // Idempotent: double-clicks and retries report the existing decision.
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleProposalService.ToDto(proposal, includePay));

        var actor = FinanceFunctions.ActorFor(user);
        if (!approve)
        {
            if (!await proposals.DecideAsync(proposal, "rejected", actor, "Rejected by an HR user."))
                return await ConflictAsync(req);
            await handoffs.PublishHrDecisionAsync(proposal.RunId);
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleProposalService.ToDto(proposal, includePay));
        }

        if (PeopleProposalValidator.RequiresPayWrite(proposal.Kind) && !user.HasScope(FunctionScopes.PeoplePayWrite))
            return await FinanceAgentHttp.ErrorAsync(req, "Approving a pay adjustment requires people.pay.write.", HttpStatusCode.Forbidden);

        if (!proposal.Executable || PeopleProposalExecutor.IsAcknowledgeOnly(proposal.Kind))
        {
            if (!await proposals.DecideAsync(proposal, "acknowledged", actor, "Acknowledged by an HR user."))
                return await ConflictAsync(req);
            await handoffs.PublishHrDecisionAsync(proposal.RunId);
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleProposalService.ToDto(proposal, includePay));
        }

        // Claim the proposal first so two approvers cannot both execute it.
        if (!await proposals.DecideAsync(proposal, "approved", actor, "Approved; executing."))
            return await ConflictAsync(req);
        string status, outcome;
        try
        {
            outcome = await PeopleProposalExecutor.ExecuteAsync(actions, proposal, actor, CancellationToken.None);
            status = "executed";
        }
        catch (PeopleAgentActionException ex)
        {
            status = "failed";
            outcome = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[PeopleProposal] Execution failed for {ProposalId}.", proposal.ProposalId);
            status = "failed";
            outcome = "The HR action could not be completed.";
        }
        var latest = await proposals.GetProposalAsync(id) ?? proposal;
        await proposals.DecideAsync(latest, status, actor, outcome);
        await handoffs.PublishHrDecisionAsync(proposal.RunId);
        if (status == "executed")
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, PeopleProposalService.ToDto(latest, includePay));
        await runs.PublishChangedAsync();
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.Conflict,
            new { error = outcome, proposal = PeopleProposalService.ToDto(latest, includePay) });
    }

    private static Task<HttpResponseData> ConflictAsync(HttpRequestData req) =>
        FinanceAgentHttp.ErrorAsync(req, "Proposal was decided by another request.", HttpStatusCode.Conflict);
}
