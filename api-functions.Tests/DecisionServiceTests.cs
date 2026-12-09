using System.Net;
using System.Text;
using System.Text.Json;
using api_functions.Services;
using Azure.Core;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctions.Tests;

public class DecisionServiceTests
{
    private static readonly DecisionChoice[] Choices =
    [
        new("approve", "Fine to publish."),
        new("hold", "Needs a human."),
        new("reject", "Spam or abuse.")
    ];

    [Fact]
    public async Task Confident_choice_is_decided_and_request_uses_the_decisions_contract()
    {
        var handler = new DecisionHandler(HttpStatusCode.OK,
            """{"answers":[{"type":"choice","name":"review_moderation","choice":"reject","confidence":0.91}]}""");
        var (service, capture, telemetry) = Create(handler);
        using var _ = telemetry;

        var outcome = await service.ChooseAsync("review_moderation", "buy cheap pills", "Moderate this review.", Choices, 0.8);

        Assert.True(outcome.IsConfident);
        Assert.Equal("reject", outcome.Choice);
        Assert.Equal("https://aoai.test/openai/v1/decisions", handler.RequestUri);
        Assert.Equal("Bearer", handler.Scheme);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("luna", body.RootElement.GetProperty("model").GetString());
        var question = Assert.Single(body.RootElement.GetProperty("questions").EnumerateArray());
        Assert.Equal("choice", question.GetProperty("type").GetString());
        Assert.Equal(3, question.GetProperty("choices").GetArrayLength());
        var evaluated = Assert.Single(capture.Items.OfType<EventTelemetry>(), item => item.Name == "Decision.Evaluated");
        Assert.Equal("decided", evaluated.Properties["Status"]);
        Assert.DoesNotContain("pills", string.Join("|", evaluated.Properties.Values));
    }

    [Theory]
    [InlineData("""{"answers":[{"type":"choice","name":"review_moderation","choice":"approve","confidence":0.5}]}""", "abstained")]
    [InlineData("""{"answers":[{"type":"choice","name":"review_moderation","choice":"delete-everything","confidence":0.99}]}""", "abstained")]
    [InlineData("""{"answers":[{"type":"refusal","name":"review_moderation"}]}""", "refused")]
    [InlineData("""{"answers":[]}""", "failed")]
    [InlineData("not json", "failed")]
    public async Task Low_confidence_unknown_refused_or_malformed_answers_abstain(string response, string status)
    {
        var (service, _, telemetry) = Create(new DecisionHandler(HttpStatusCode.OK, response));
        using var _ = telemetry;

        var outcome = await service.ChooseAsync("review_moderation", "text", "Moderate.", Choices, 0.8);

        Assert.False(outcome.IsConfident);
        Assert.Equal(status, outcome.Status);
    }

    [Fact]
    public async Task Service_errors_and_timeouts_abstain_without_throwing()
    {
        var (failing, _, t1) = Create(new DecisionHandler(HttpStatusCode.TooManyRequests, "{}"));
        using var __ = t1;
        Assert.Equal("failed", (await failing.ChooseAsync("x", "t", "i", Choices, 0.5)).Status);

        var (slow, _, t2) = Create(new DecisionHandler(HttpStatusCode.OK, "{}", delay: TimeSpan.FromSeconds(10)),
            TimeSpan.FromMilliseconds(50));
        using var ___ = t2;
        Assert.Equal("failed", (await slow.ChooseAsync("x", "t", "i", Choices, 0.5)).Status);
    }

    [Theory]
    [InlineData("", "luna")]
    [InlineData("https://aoai.test/", "")]
    [InlineData("http://aoai.test/", "luna")]
    public async Task Missing_configuration_disables_the_service_without_calling_it(string endpoint, string deployment)
    {
        var handler = new DecisionHandler(HttpStatusCode.OK, "{}");
        var (service, _, telemetry) = Create(handler, endpoint: endpoint, deployment: deployment);
        using var _ = telemetry;

        var outcome = await service.ChooseAsync("x", "t", "i", Choices, 0.5);

        Assert.False(service.IsEnabled);
        Assert.Equal("disabled", outcome.Status);
        Assert.Null(handler.RequestUri);
    }

    private static (DecisionService, TelemetryTestCapture, IDisposable) Create(DecisionHandler handler,
        TimeSpan? timeout = null, string endpoint = "https://aoai.test/", string deployment = "luna")
    {
        var capture = new TelemetryTestCapture();
        var configuration = capture.CreateConfiguration();
        var service = new DecisionService(new StaticCredential(), new Factory(handler), new TelemetryClient(configuration),
            NullLogger<DecisionService>.Instance, endpoint, deployment, timeout);
        return (service, capture, configuration);
    }

    private sealed class StaticCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal("https://cognitiveservices.azure.com/.default", Assert.Single(requestContext.Scopes));
            return ValueTask.FromResult(GetToken(requestContext, cancellationToken));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DecisionHandler(HttpStatusCode status, string response, TimeSpan? delay = null) : HttpMessageHandler
    {
        public string? RequestUri { get; private set; }
        public string? Scheme { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri!.ToString();
            Scheme = request.Headers.Authorization?.Scheme;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (delay is { } wait)
                await Task.Delay(wait, cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
