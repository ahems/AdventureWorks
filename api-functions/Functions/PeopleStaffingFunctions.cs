using System.Net;
using System.Text.Json;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>
/// Roster, staffing coverage and candidate reads (people.read) plus validated roster edits and
/// publishing (people.write). Publishing emits <c>roster-published</c> to manufacturing-ops.
/// </summary>
public class PeopleStaffingFunctions
{
    public const int DefaultCoverageDays = 14;

    private readonly RosterService _roster;
    private readonly StaffingCoverageService _coverage;

    public PeopleStaffingFunctions(RosterService roster, StaffingCoverageService coverage)
    {
        _roster = roster;
        _coverage = coverage;
    }

    [Function("PeopleRoster")]
    public async Task<HttpResponseData> Roster(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/roster")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryRange(req, 7, out var from, out var to)
            || !TryOptional(req.Query["departmentId"], Int, out var departmentId)
            || !TryOptional(req.Query["locationId"], Int, out var locationId))
            return await ErrorAsync(req, "from/to must be dates (yyyy-MM-dd); departmentId and locationId must be integers.");
        return await WriteAsync(req, HttpStatusCode.OK,
            new { items = await _roster.ListAsync(from, to, departmentId, locationId, context.CancellationToken) });
    }

    [Function("PeopleStaffingCoverage")]
    public async Task<HttpResponseData> Coverage(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/staffing/coverage")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryRange(req, DefaultCoverageDays, out var from, out var to))
            return await ErrorAsync(req, "from and to must be dates (yyyy-MM-dd).");
        return await WriteAsync(req, HttpStatusCode.OK, await _coverage.GetCoverageAsync(from, to, context.CancellationToken));
    }

    [Function("PeopleStaffingCandidates")]
    public async Task<HttpResponseData> Candidates(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/staffing/candidates")] HttpRequestData req,
        FunctionContext context)
    {
        var workDate = Date(req.Query["workDate"]);
        var shiftId = Int(req.Query["shiftId"]);
        if (workDate == null || shiftId is not (>= 1 and <= 255))
            return await ErrorAsync(req, "workDate (yyyy-MM-dd) and shiftId are required.");
        if (!TryOptional(req.Query["departmentId"], Int, out var departmentId)
            || !TryOptional(req.Query["locationId"], Int, out var locationId))
            return await ErrorAsync(req, "departmentId and locationId must be integers.");
        return await WriteAsync(req, HttpStatusCode.OK, new
        {
            items = await _coverage.GetCandidatesAsync(workDate.Value, shiftId.Value, departmentId, locationId, context.CancellationToken),
        });
    }

    /// <summary>
    /// Accepts a single assignment action (returns the RosterAssignment), or a batch — a JSON array or
    /// <c>{ assignments:[…], source?, agentRunId?, proposalId? }</c> — of creates (returns created + rejected).
    /// </summary>
    [Function("PeopleRosterAssignments")]
    public async Task<HttpResponseData> Assignments(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/roster/assignments")] HttpRequestData req,
        FunctionContext context)
    {
        JsonElement body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<JsonElement>(req.Body, Json);
        }
        catch (JsonException)
        {
            return await ErrorAsync(req, "Request body must be JSON.");
        }

        var actor = Actor(context);
        try
        {
            if (body.ValueKind == JsonValueKind.Array
                || (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("assignments", out _)))
            {
                var batch = body.ValueKind == JsonValueKind.Array
                    ? new BatchRequest(body.Deserialize<List<RosterAssignmentRequest>>(Json), null, null, null)
                    : body.Deserialize<BatchRequest>(Json);
                if (batch?.Assignments is not { Count: > 0 })
                    return await ErrorAsync(req, "assignments must be a non-empty array.");
                var result = await _roster.CreateAssignmentsAsync(batch.Assignments, batch.Source ?? "Human", batch.AgentRunId,
                    batch.ProposalId, actor, context.CancellationToken);
                return await WriteAsync(req, HttpStatusCode.OK, result);
            }
            if (body.ValueKind != JsonValueKind.Object)
                return await ErrorAsync(req, "Request body must be a JSON object or array.");

            var single = body.Deserialize<RosterAssignmentRequest>(Json)!;
            var assignment = await _roster.ApplyAsync(single, actor, context.CancellationToken);
            return await WriteAsync(req, (single.Action ?? "create").Equals("create", StringComparison.OrdinalIgnoreCase)
                ? HttpStatusCode.Created : HttpStatusCode.OK, assignment);
        }
        catch (JsonException)
        {
            return await ErrorAsync(req, "Invalid assignment fields (workDate must be yyyy-MM-dd; ids must be integers).");
        }
        catch (PeopleValidationException ex)
        {
            return await ValidationAsync(req, ex);
        }
    }

    [Function("PeopleRosterPublish")]
    public async Task<HttpResponseData> Publish(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/roster/publish")] HttpRequestData req,
        FunctionContext context)
    {
        var (body, error) = await ReadAsync<PublishRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        var from = Date(body.From);
        var to = Date(body.To);
        if (from == null || to == null)
            return await ErrorAsync(req, "from and to are required dates (yyyy-MM-dd).");
        return await WriteGuardedAsync(req, async () => new
        {
            published = await _roster.PublishAsync(from.Value, to.Value, body.OnlySource, body.AgentRunId, Actor(context),
                context.CancellationToken),
        });
    }

    private static bool TryRange(HttpRequestData req, int defaultDays, out DateTime from, out DateTime to)
    {
        var today = DateTime.UtcNow.Date;
        from = today;
        to = today.AddDays(defaultDays - 1);
        if (!TryOptional(req.Query["from"], Date, out var f) || !TryOptional(req.Query["to"], Date, out var t))
            return false;
        from = f ?? today;
        to = t ?? from.AddDays(defaultDays - 1);
        return true;
    }

    public sealed record BatchRequest(List<RosterAssignmentRequest>? Assignments, string? Source, string? AgentRunId, string? ProposalId);

    public sealed record PublishRequest(string? From, string? To, string? OnlySource, string? AgentRunId);
}
