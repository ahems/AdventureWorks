using System.Net;
using System.Text;
using System.Text.Json;
using api_functions.Services;
using Azure.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace api_functions.Tests;

public sealed class AiQualityServiceTests
{
    private const string Project = "https://account.services.ai.azure.com/api/projects/demo";
    private const string Attack = "ATTACK-PROMPT-SHOULD-NEVER-LEAK";

    private static readonly Dictionary<string, string> Responses = new()
    {
        ["/openai/v1/evals"] = """
            {"data":[
              {"id":"eval_aw","name":"eshop quality","metadata":{"app":"adventureworks","target":"eshop","kind":"evaluation"}},
              {"id":"eval_other","name":"someone else","metadata":{"app":"contoso"}},
              {"id":"eval_untagged","name":"untagged"}]}
            """,
        ["/openai/v1/evals/eval_aw/runs"] = """
            {"data":[{"id":"run_1","name":"run <b>one</b>","status":"completed","created_at":1795000000,
              "metadata":{"gitSha":"abc1234"},
              "report_url":"https://ai.azure.com/resource/build/evaluation/run_1",
              "result_counts":{"passed":8,"failed":2,"errored":0,"total":10},
              "per_testing_criteria_results":[{"testing_criteria":"coherence","passed":5,"failed":0},{"name":"violence","passed":3,"failed":2}]}]}
            """,
        ["/openai/v1/evals/eval_other/runs"] = """{"data":[{"id":"run_x","status":"completed"}]}""",
        ["/openai/v1/evals/eval_aw"] = """{"id":"eval_aw","name":"eshop quality","metadata":{"app":"adventureworks"}}""",
        ["/openai/v1/evals/eval_other"] = """{"id":"eval_other","metadata":{"app":"contoso"}}""",
        ["/openai/v1/evals/eval_aw/runs/run_1"] = """{"id":"run_1","status":"completed","report_url":"https://evil.example/x"}""",
        ["/openai/v1/evals/eval_aw/runs/run_1/output_items"] = $$$"""
            {"has_more":true,"data":[{"id":"item_1","status":"completed",
              "datasource_item":{"query":"{{{Attack}}}"},
              "sample":{"output_text":"{{{Attack}}}"},
              "results":[{"name":"violence","score":1,"passed":true,"label":"pass","reason":"{{{Attack}}}","sample":{"input":"{{{Attack}}}"}}]}]}
            """,
    };

    private static AiQualityService Service(string? endpoint = Project) =>
        new(new FakeCredential(), new FakeFactory(Responses), NullLogger<AiQualityService>.Instance, endpoint);

    [Fact]
    public async Task Lists_only_adventureworks_runs_with_sanitized_aggregates()
    {
        var list = await Service().ListRunsAsync(CancellationToken.None);

        Assert.Equal("available", list.Status);
        var run = Assert.Single(list.Runs);
        Assert.Equal(("eval_aw", "run_1", "eshop", "evaluation", "abc1234"), (run.EvalId, run.RunId, run.Target, run.Kind, run.GitSha));
        Assert.Equal("run bone/b", run.RunName);
        Assert.Equal((8, 2, 10), (run.Passed, run.Failed, run.Total));
        Assert.Equal(["coherence", "violence"], run.Criteria.Select(c => c.Name));
        Assert.Equal("https://ai.azure.com/resource/build/evaluation/run_1", run.ReportUrl);
    }

    [Fact]
    public async Task Run_detail_projects_scores_only_and_never_prompts_responses_or_reasons()
    {
        var detail = await Service().GetRunAsync("eval_aw", "run_1", CancellationToken.None);

        Assert.NotNull(detail);
        Assert.True(detail!.Truncated);
        Assert.Null(detail.Run.ReportUrl);
        var result = Assert.Single(Assert.Single(detail.Items).Results);
        Assert.Equal(("violence", 1d, true, "pass"), (result.Name, result.Score, result.Passed, result.Label));
        Assert.DoesNotContain(Attack, JsonSerializer.Serialize(detail));
    }

    [Fact]
    public async Task Run_detail_hides_evaluations_owned_by_other_apps()
    {
        Assert.Null(await Service().GetRunAsync("eval_other", "run_x", CancellationToken.None));
    }

    [Theory]
    [InlineData("../evals")]
    [InlineData("eval?x=1")]
    [InlineData("")]
    public async Task Run_detail_rejects_unsafe_ids(string id)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Service().GetRunAsync(id, "run_1", CancellationToken.None));
    }

    [Fact]
    public async Task Unconfigured_project_reports_unavailable_without_calling_foundry()
    {
        var list = await Service(null).ListRunsAsync(CancellationToken.None);
        Assert.Equal("unavailable", list.Status);
        Assert.Empty(list.Runs);
    }

    [Theory]
    [InlineData("https://ai.azure.com/x", true)]
    [InlineData("https://eastus.ai.azure.com/x", true)]
    [InlineData("http://ai.azure.com/x", false)]
    [InlineData("https://ai.azure.com.evil.example/x", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Report_links_are_limited_to_the_foundry_portal(string url, bool allowed)
    {
        Assert.Equal(allowed, AiQualityService.SafeReportUrl(url) is not null);
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class FakeFactory(Dictionary<string, string> responses) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(responses));
    }

    private sealed class Handler(Dictionary<string, string> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri!.AbsolutePath["/api/projects/demo".Length..];
            return Task.FromResult(responses.TryGetValue(path, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
