using System.Net;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>Manufacturing view of the day's published roster (manufacturing.read; no pay or personal fields).</summary>
public class ManufacturingRosterFunctions
{
    private readonly RosterService _roster;

    public ManufacturingRosterFunctions(RosterService roster)
    {
        _roster = roster;
    }

    [Function("ManufacturingWorkforceRoster")]
    public async Task<HttpResponseData> Roster(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "manufacturing/workforce/roster")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["date"], Date, out var date))
            return await ErrorAsync(req, "date must be a date (yyyy-MM-dd).");
        return await WriteAsync(req, HttpStatusCode.OK,
            await _roster.GetManufacturingRosterAsync(date ?? DateTime.UtcNow.Date, context.CancellationToken));
    }
}
