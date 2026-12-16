using System.Net;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>Timecards and time-off. GETs are pure reads (people.read); decisions need people.write.</summary>
public class PeopleTimeFunctions
{
    private readonly TimekeepingService _timekeeping;
    private readonly TimeOffService _timeOff;

    public PeopleTimeFunctions(TimekeepingService timekeeping, TimeOffService timeOff)
    {
        _timekeeping = timekeeping;
        _timeOff = timeOff;
    }

    [Function("PeopleTimecards")]
    public async Task<HttpResponseData> Timecards(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/timecards")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["payPeriodId"], Int, out var payPeriodId)
            || !TryOptional(req.Query["departmentId"], Int, out var departmentId)
            || !TryOptional(req.Query["first"], Int, out var first)
            || !TryOptional(req.Query["after"], Long, out var after))
            return await ErrorAsync(req, "payPeriodId, departmentId, first and after must be integers.");
        var status = string.IsNullOrWhiteSpace(req.Query["status"]) ? null : req.Query["status"]!.Trim();
        return await WriteGuardedAsync(req, async () => await _timekeeping.ListAsync(payPeriodId, status, req.Query["exception"],
            departmentId, first ?? 100, after, context.CancellationToken));
    }

    [Function("PeopleTimecardDecision")]
    public async Task<HttpResponseData> TimecardDecision(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/timecards/{id:long}/decision")] HttpRequestData req,
        long id, FunctionContext context)
    {
        var (body, error) = await ReadAsync<TimecardDecisionRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        return await WriteGuardedAsync(req, async () => await _timekeeping.DecideAsync(id, body.Decision, body.Reason,
            body.ClockIn?.UtcDateTime, body.ClockOut?.UtcDateTime, body.BreakMinutes, Actor(context), context.CancellationToken));
    }

    [Function("PeopleApproveCleanTimecards")]
    public async Task<HttpResponseData> ApproveClean(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/timecards/approve-clean")] HttpRequestData req,
        FunctionContext context)
    {
        var (body, error) = await ReadAsync<ApproveCleanRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        if (body.PayPeriodId is not > 0)
            return await ErrorAsync(req, "payPeriodId is required.");
        return await WriteGuardedAsync(req, async () => new
        {
            approved = await _timekeeping.ApproveCleanAsync(body.PayPeriodId.Value, body.TimecardIds, Actor(context),
                context.CancellationToken),
        });
    }

    [Function("PeopleTimeOff")]
    public async Task<HttpResponseData> TimeOff(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/time-off")] HttpRequestData req,
        FunctionContext context)
    {
        if (!TryOptional(req.Query["from"], Date, out var from) || !TryOptional(req.Query["to"], Date, out var to))
            return await ErrorAsync(req, "from and to must be dates (yyyy-MM-dd).");
        var status = string.IsNullOrWhiteSpace(req.Query["status"]) ? null : req.Query["status"]!.Trim();
        return await WriteGuardedAsync(req, async () => new
        {
            items = await _timeOff.ListAsync(status, from, to, context.CancellationToken),
        });
    }

    [Function("PeopleCreateTimeOff")]
    public async Task<HttpResponseData> CreateTimeOff(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/time-off")] HttpRequestData req,
        FunctionContext context)
    {
        var (body, error) = await ReadAsync<TimeOffCreateRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        if (body.BusinessEntityId is not > 0)
            return await ErrorAsync(req, "businessEntityId is required.");
        return await WriteGuardedAsync(req, async () => await _timeOff.CreateAsync(body.BusinessEntityId.Value, body.Type,
            Date(body.StartDate), Date(body.EndDate), body.Hours, body.Note, Actor(context), context.CancellationToken),
            HttpStatusCode.Created);
    }

    [Function("PeopleTimeOffDecision")]
    public async Task<HttpResponseData> TimeOffDecision(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/time-off/{id:int}/decision")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var (body, error) = await ReadAsync<TimeOffDecisionRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        return await WriteGuardedAsync(req, async () =>
            await _timeOff.DecideAsync(id, body.Decision, body.Note, Actor(context), context.CancellationToken));
    }

    public sealed record TimecardDecisionRequest(string? Decision, string? Reason, DateTimeOffset? ClockIn, DateTimeOffset? ClockOut,
        int? BreakMinutes);

    public sealed record ApproveCleanRequest(int? PayPeriodId, List<long>? TimecardIds);

    public sealed record TimeOffCreateRequest(int? BusinessEntityId, string? Type, string? StartDate, string? EndDate, decimal? Hours,
        string? Note);

    public sealed record TimeOffDecisionRequest(string? Decision, string? Note);
}
