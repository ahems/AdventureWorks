using System.Net;
using ApiFunctions.Auth;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>
/// People directory: overview, employee search/profile, org chart, departments and transfers.
/// GETs are pure reads (people.read). The profile's <c>pay</c> block needs people.pay.read and its
/// <c>sensitive</c> block needs people.write; the national ID is always masked.
/// </summary>
public class PeopleFunctions
{
    private readonly PeopleDirectoryService _directory;

    public PeopleFunctions(PeopleDirectoryService directory)
    {
        _directory = directory;
    }

    [Function("PeopleOverview")]
    public async Task<HttpResponseData> Overview(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/overview")] HttpRequestData req,
        FunctionContext context)
        => await WriteAsync(req, HttpStatusCode.OK, await _directory.GetOverviewAsync(context.CancellationToken));

    [Function("PeopleEmployees")]
    public async Task<HttpResponseData> Employees(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/employees")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["departmentId"], Int, out var departmentId)
            || !TryOptional(req.Query["shiftId"], Int, out var shiftId)
            || !TryOptional(req.Query["first"], Int, out var first)
            || !TryOptional(req.Query["after"], Int, out var after)
            || !TryOptional(req.Query["current"], Bool, out var current))
            return await ErrorAsync(req, "departmentId, shiftId, first and after must be integers; current must be true or false.");
        var type = req.Query["type"]?.Trim().ToLowerInvariant();
        return await WriteGuardedAsync(req, async () => await _directory.SearchAsync(req.Query["search"], departmentId, shiftId, type,
            current ?? true, first ?? 50, after, context.CancellationToken));
    }

    [Function("PeopleEmployeeProfile")]
    public async Task<HttpResponseData> Profile(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/employees/{id:int}")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var profile = await _directory.GetProfileAsync(id,
            includePay: HasScope(context, FunctionScopes.PeoplePayRead),
            includeSensitive: HasScope(context, FunctionScopes.PeopleWrite),
            context.CancellationToken);
        return profile == null ? await NotFoundAsync(req, "Employee not found.") : await WriteAsync(req, HttpStatusCode.OK, profile);
    }

    [Function("PeopleOrgChart")]
    public async Task<HttpResponseData> OrgChart(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/org-chart")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["rootId"], Int, out var rootId))
            return await ErrorAsync(req, "rootId must be an integer.");
        return await WriteAsync(req, HttpStatusCode.OK,
            new { nodes = await _directory.GetOrgChartAsync(rootId, context.CancellationToken) });
    }

    [Function("PeopleDepartments")]
    public async Task<HttpResponseData> Departments(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/departments")] HttpRequestData req,
        FunctionContext context)
        => await WriteAsync(req, HttpStatusCode.OK, await _directory.GetDepartmentsAsync(context.CancellationToken));

    [Function("PeopleTransferEmployee")]
    public async Task<HttpResponseData> Transfer(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "people/employees/{id:int}/assignment")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var (body, error) = await ReadAsync<TransferRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        if (body.DepartmentId is not > 0 || body.ShiftId is not > 0)
            return await ErrorAsync(req, "departmentId and shiftId are required.");
        var startDate = Date(body.StartDate);
        if (startDate == null)
            return await ErrorAsync(req, "startDate must be a date (yyyy-MM-dd).");

        return await WriteGuardedAsync(req, async () =>
        {
            await _directory.TransferAsync(id, body.DepartmentId.Value, body.ShiftId.Value, startDate.Value, body.Reason,
                Actor(context), context.CancellationToken);
            return await _directory.GetProfileAsync(id, HasScope(context, FunctionScopes.PeoplePayRead),
                HasScope(context, FunctionScopes.PeopleWrite), context.CancellationToken);
        });
    }

    public sealed record TransferRequest(int? DepartmentId, int? ShiftId, string? StartDate, string? Reason);
}
