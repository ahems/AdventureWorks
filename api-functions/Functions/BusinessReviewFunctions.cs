using System.Net;
using System.Text.Json;
using ApiFunctions.Auth;
using api_functions.Models;
using api_functions.Services;
using Azure;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

public sealed class BusinessReviewFunctions(BusinessReviewService service, ILogger<BusinessReviewFunctions> logger)
{
    [Function(nameof(GetBusinessReviews))]
    public Task<HttpResponseData> GetBusinessReviews(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "business-reviews")] HttpRequestData req,
        FunctionContext context) => Handle(req, context, service.Dashboard);

    [Function(nameof(StartBusinessReview))]
    public Task<HttpResponseData> StartBusinessReview(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "business-reviews")] HttpRequestData req,
        FunctionContext context) => Handle(req, context, async actor =>
            new { id = await service.Start(actor, await Body<StartReview>(req)) });

    [Function(nameof(DecideBusinessReview))]
    public Task<HttpResponseData> DecideBusinessReview(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "business-reviews/{id:guid}/decision")] HttpRequestData req,
        FunctionContext context, Guid id) => Handle(req, context, async actor =>
    {
        await service.Decide(actor, id, await Body<ReviewAction>(req), context.CancellationToken);
        return new { id };
    });

    [Function(nameof(SetBusinessReviewPolicy))]
    public Task<HttpResponseData> SetBusinessReviewPolicy(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "business-reviews/policy")] HttpRequestData req,
        FunctionContext context) => Handle(req, context, async actor =>
    {
        await service.SetPolicy(actor, await Body<ReviewPolicy>(req));
        return new { actor.Name };
    });

    [Function(nameof(ManageBusinessReviewMemory))]
    public Task<HttpResponseData> ManageBusinessReviewMemory(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "business-reviews/{id:guid}/memory")] HttpRequestData req,
        FunctionContext context, Guid id) => Handle(req, context, async actor =>
    {
        await service.ManageLesson(actor, id, await Body<LessonAction>(req), context.CancellationToken);
        return new { id };
    });

    private static async Task<T> Body<T>(HttpRequestData req)
    {
        try { return await JsonSerializer.DeserializeAsync<T>(req.Body, FinanceAgentHttp.Json) ?? throw new ReviewError("Missing request."); }
        catch (JsonException) { throw new ReviewError("Malformed review request."); }
    }

    private async Task<HttpResponseData> Handle(HttpRequestData req, FunctionContext context, Func<ReviewActor, Task<object>> operation)
    {
        try
        {
            var result = await operation(ReviewActor.Resolve(FunctionUser.Current(context)));
            return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, result);
        }
        catch (ReviewError ex) { return await FinanceAgentHttp.ErrorAsync(req, ex.Message, ex.Status); }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            return await FinanceAgentHttp.ErrorAsync(req, "Already submitted or changed by another reviewer.", HttpStatusCode.Conflict);
        }
        catch (Exception ex) when (ex is RequestFailedException or HttpRequestException or InvalidDataException)
        {
            logger.LogError("Review dependency unavailable ({Failure}).", ex.GetType().Name);
            return await FinanceAgentHttp.ErrorAsync(req, "Review dependency unavailable.", HttpStatusCode.ServiceUnavailable);
        }
    }

    [Function(nameof(BusinessReviewQueue))]
    public Task BusinessReviewQueue([QueueTrigger(BusinessReviewService.QueueName)] string message,
        FunctionContext context) => service.Process(Guid.ParseExact(message, "N"), context.CancellationToken);

    [Function(nameof(BusinessReviewMaintenance))]
    public Task BusinessReviewMaintenance([TimerTrigger("0 */2 * * * *")] TimerInfo timer) => service.Maintain();
}
