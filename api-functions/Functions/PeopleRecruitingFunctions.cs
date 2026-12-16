using System.Net;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using static api_functions.Functions.PeopleHttp;

namespace api_functions.Functions;

/// <summary>Recruiting pipeline reads (people.read), parsed from JobCandidate résumés without contact details.</summary>
public class PeopleRecruitingFunctions
{
    private readonly RecruitingService _recruiting;

    public PeopleRecruitingFunctions(RecruitingService recruiting)
    {
        _recruiting = recruiting;
    }

    [Function("PeopleRecruitingCandidates")]
    public async Task<HttpResponseData> Candidates(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/recruiting/candidates")] HttpRequestData req,
        FunctionContext context)
        => await WriteAsync(req, HttpStatusCode.OK, new { items = await _recruiting.ListAsync(context.CancellationToken) });

    [Function("PeopleRecruitingCandidate")]
    public async Task<HttpResponseData> Candidate(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "people/recruiting/candidates/{id:int}")] HttpRequestData req,
        int id, FunctionContext context)
    {
        var candidate = await _recruiting.GetAsync(id, context.CancellationToken);
        return candidate == null ? await NotFoundAsync(req, "Candidate not found.") : await WriteAsync(req, HttpStatusCode.OK, candidate);
    }
}
