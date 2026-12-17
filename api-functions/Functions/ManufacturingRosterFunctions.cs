using System.Net;
using ApiFunctions.Auth;
using api_functions.Models;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>Manufacturing view of the day's published roster (manufacturing.read; no pay or personal fields).</summary>
public class ManufacturingRosterFunctions(RosterService roster, AgentHandoffFlows handoffs)
{
    [Function("ManufacturingWorkforceRoster")]
    public async Task<HttpResponseData> Roster(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "manufacturing/workforce/roster")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["date"], Date, out var date))
            return await ErrorAsync(req, "date must be a date (yyyy-MM-dd).");
        var day = await roster.GetManufacturingRosterAsync(date ?? DateTime.UtcNow.Date, context.CancellationToken);
        var review = await handoffs.ReadHrOutcomeAsync(AgentHandoffEntity.ManufacturingAgent,
            AgentHandoffFlows.ManufacturingRequestId(day.Date), context.CancellationToken);
        var blocked = day.Coverage.Any(c => c.Status == "gap")
            ? await handoffs.HrRequestBlockAsync(PeopleAgentTriggerNames.ManufacturingHandoff) : null;
        return await WriteAsync(req, HttpStatusCode.OK,
            new
            {
                day.Date, day.Items, day.Coverage, hrReview = review, hrReviewUnavailable = blocked,
                canRequestHrReview = FunctionUser.Current(context).HasScope(FunctionScopes.ManufacturingWrite),
            });
    }

    [Function(nameof(RequestManufacturingHrReview))]
    public async Task<HttpResponseData> RequestManufacturingHrReview(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "manufacturing/workforce/roster/hr-review")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["date"], Date, out var date) || date is null)
            return await ErrorAsync(req, "date is required (yyyy-MM-dd).");
        var day = await roster.GetManufacturingRosterAsync(date.Value, context.CancellationToken);
        if (!day.Items.Any(i => i.Status == "rostered") || !day.Coverage.Any(c => c.Status == "gap"))
            return await WriteAsync(req, HttpStatusCode.Conflict, new { error = "There are no gaps in the published roster for this date." });
        var result = await handoffs.SendManufacturingRequestAsync(day.Date,
            FinanceFunctions.ActorFor(FunctionUser.Current(context)), context.CancellationToken);
        if (result.Error is { } error) return await WriteAsync(req, (HttpStatusCode)result.Status, new { error });
        return await WriteAsync(req, (HttpStatusCode)result.Status, new { status = result.Handoff!.Status });
    }
}
