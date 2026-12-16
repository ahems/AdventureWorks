using System.Net;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>
/// Compensation (k-anonymous aggregates, pay history, pay changes) and payroll runs.
/// Reads need people.pay.read; writes need people.pay.write.
/// </summary>
public class PeopleCompensationFunctions
{
    private readonly CompensationService _compensation;
    private readonly PayrollRunService _payroll;

    public PeopleCompensationFunctions(CompensationService compensation, PayrollRunService payroll)
    {
        _compensation = compensation;
        _payroll = payroll;
    }

    [Function("PeopleCompensationSummary")]
    public async Task<HttpResponseData> Summary(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/compensation/summary")] HttpRequestData req,
        FunctionContext context)
        => await WriteAsync(req, HttpStatusCode.OK, await _compensation.GetSummaryAsync(context.CancellationToken));

    [Function("PeoplePayHistory")]
    public async Task<HttpResponseData> PayHistory(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/employees/{id:int}/pay-history")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var items = await _compensation.GetPayHistoryAsync(id, context.CancellationToken);
        return items == null ? await NotFoundAsync(req, "Employee not found.") : await WriteAsync(req, HttpStatusCode.OK, new { items });
    }

    [Function("PeoplePayChange")]
    public async Task<HttpResponseData> PayChange(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/pay-changes")] HttpRequestData req,
        FunctionContext context)
    {
        var (body, error) = await ReadAsync<PayChangeRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        var effectiveDate = Date(body.EffectiveDate);
        if (body.BusinessEntityId is not > 0 || body.Rate == null || body.PayFrequency == null || effectiveDate == null)
            return await ErrorAsync(req, "businessEntityId, rate, payFrequency and effectiveDate (yyyy-MM-dd) are required.");
        return await WriteGuardedAsync(req, async () =>
        {
            await _compensation.RecordPayChangeAsync(body.BusinessEntityId.Value, body.Rate.Value, body.PayFrequency.Value,
                effectiveDate.Value, body.Reason, body.ProposalId, Actor(context), context.CancellationToken);
            return new { ok = true };
        });
    }

    [Function("PeoplePayrollRuns")]
    public async Task<HttpResponseData> Runs(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/payroll/runs")] HttpRequestData req,
        FunctionContext context)
        => await WriteAsync(req, HttpStatusCode.OK, new { items = await _payroll.ListAsync(context.CancellationToken) });

    [Function("PeoplePayrollRun")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/payroll/runs/{id:int}")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var run = await _payroll.GetAsync(id, context.CancellationToken);
        return run == null ? await NotFoundAsync(req, "Payroll run not found.") : await WriteAsync(req, HttpStatusCode.OK, run);
    }

    [Function("PeopleCreatePayrollRun")]
    public async Task<HttpResponseData> CreateRun(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/payroll/runs")] HttpRequestData req,
        FunctionContext context)
    {
        var (body, error) = await ReadAsync<CreateRunRequest>(req);
        if (body == null) return await ErrorAsync(req, error!);
        if (body.PayPeriodId is not > 0)
            return await ErrorAsync(req, "payPeriodId is required.");
        return await WriteGuardedAsync(req, async () =>
            await _payroll.CreateAsync(body.PayPeriodId.Value, Actor(context), context.CancellationToken), HttpStatusCode.Created);
    }

    [Function("PeopleApprovePayrollRun")]
    public async Task<HttpResponseData> ApproveRun(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "people/payroll/runs/{id:int}/approve")] HttpRequestData req,
        int id, FunctionContext context)
        => await WriteGuardedAsync(req, async () => await _payroll.ApproveAsync(id, Actor(context), context.CancellationToken));

    public sealed record PayChangeRequest(int? BusinessEntityId, decimal? Rate, int? PayFrequency, string? EffectiveDate, string? Reason,
        string? ProposalId);

    public sealed record CreateRunRequest(int? PayPeriodId);
}
