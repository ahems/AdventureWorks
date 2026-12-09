#nullable enable
using System.Net;
using System.Text.Json;
using ApiFunctions.Auth;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace api_functions.Functions;

/// <summary>Pure-read admin view of Foundry evaluation and red-team runs (tests/ai-quality).</summary>
public sealed class AiQualityFunctions(AiQualityService quality)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Function("AiQualityRuns")]
    public Task<HttpResponseData> Runs(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "ai-quality/runs")] HttpRequestData request,
        FunctionContext context) => ExecuteAsync(request, context,
        async () => (HttpStatusCode.OK, (object)await quality.ListRunsAsync(context.CancellationToken)));

    [Function("AiQualityRun")]
    public Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "ai-quality/evals/{evalId}/runs/{runId}")] HttpRequestData request,
        string evalId, string runId, FunctionContext context) => ExecuteAsync(request, context, async () =>
    {
        var detail = await quality.GetRunAsync(evalId, runId, context.CancellationToken);
        return detail is null
            ? (HttpStatusCode.NotFound, (object)new { error = "Evaluation run not found." })
            : (HttpStatusCode.OK, (object)detail);
    });

    private static async Task<HttpResponseData> ExecuteAsync(HttpRequestData request, FunctionContext context,
        Func<Task<(HttpStatusCode Status, object Body)>> action)
    {
        if (!MonitoringFunctions.Authorized(FunctionUser.Current(context), FunctionScopes.MonitoringRead))
            return await ReplyAsync(request, HttpStatusCode.Forbidden, new { error = "Executive monitoring access is required." });
        try
        {
            var (status, body) = await action();
            return await ReplyAsync(request, status, body);
        }
        catch (ArgumentException)
        { return await ReplyAsync(request, HttpStatusCode.BadRequest, new { error = "Invalid evaluation or run ID." }); }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException)
        { return await ReplyAsync(request, HttpStatusCode.ServiceUnavailable, new { status = "unavailable", error = "Foundry evaluations are unavailable." }); }
    }

    private static async Task<HttpResponseData> ReplyAsync(HttpRequestData request, HttpStatusCode status, object body)
    {
        var response = request.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        response.Headers.Add("Cache-Control", "no-store");
        await response.WriteStringAsync(JsonSerializer.Serialize(body, Json));
        return response;
    }
}
