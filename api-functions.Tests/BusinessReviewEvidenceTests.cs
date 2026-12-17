using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using api_functions.Services;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ApiFunctions.Tests;

public class BusinessReviewEvidenceTests
{
    [Theory]
    [InlineData("Finance", "purchaseFreightCostUsd", "OrderDate")]
    [InlineData("People", "overtimePremiumCostUsd", "WorkDate")]
    [InlineData("Manufacturing", "scrapCostUsd", "EndDate")]
    public void Same_day_review_binds_the_whole_day_and_one_distinct_cost_component(
        string department, string component, string dateColumn)
    {
        var day = new DateOnly(2024, 2, 29);
        var command = BusinessReviewEvidence.BuildQuery(department, day, day, default);
        var args = JsonSerializer.SerializeToElement(command.Parameters);
        Assert.Equal(new DateTime(2024, 2, 29), args.GetProperty("From").GetDateTime());
        Assert.Equal(new DateTime(2024, 3, 1), args.GetProperty("Until").GetDateTime());
        Assert.Contains($"{dateColumn} >= @From", command.CommandText);
        Assert.Contains($"{dateColumn} < @Until", command.CommandText);
        Assert.Contains($"AS {component}", command.CommandText);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(command.CommandText, @"AS \w+CostUsd\b"));
        Assert.DoesNotContain("ActualCost", command.CommandText);
    }

    [Fact]
    public async Task Invalid_department_and_window_fail_before_contacting_sql()
    {
        var service = new BusinessReviewEvidence(new ConfigurationBuilder().Build());
        var day = new DateOnly(2026, 1, 1);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ReadAsync("Other", day, day, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.ReadAsync("People", day, day.AddDays(-1), default));
    }

    [Fact]
    public async Task Direct_items_are_scope_bound_and_forget_is_idempotent()
    {
        var store = new Store();
        var memory = store.Client();
        var text = BusinessReviewMemory.LessonOptions[0];
        string id = await memory.RememberAsync("case-A-lesson", text, default);
        Assert.Equal("memory-1", id);
        Assert.DoesNotContain("case-A", store.Scope);
        Assert.Equal(text, await memory.RecallAsync("case-A-lesson", id, default));

        await Assert.ThrowsAsync<InvalidDataException>(() => memory.RecallAsync("case-B-lesson", id, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => memory.ForgetAsync("case-B-lesson", id, default));
        Assert.Equal(0, store.Deletes);

        await memory.ForgetAsync("case-A-lesson", id, default);
        await memory.ForgetAsync("case-A-lesson", id, default);
        Assert.Null(await memory.RecallAsync("case-A-lesson", id, default));
        Assert.Equal(1, store.Deletes);
    }

    [Fact]
    public async Task Refuses_free_text_and_never_returns_expired_or_untrusted_content()
    {
        var store = new Store();
        var memory = store.Client();
        await Assert.ThrowsAsync<ArgumentException>(() => memory.RememberAsync("lesson", "Free text", default));
        await Assert.ThrowsAsync<ArgumentException>(() => memory.RecallAsync("lesson", "../other", default));
        Assert.Equal(0, store.Requests);

        var id = await memory.RememberAsync("lesson", BusinessReviewMemory.LessonOptions[1], default);
        store.UpdatedAt = DateTimeOffset.UtcNow.AddDays(-31);
        Assert.Null(await memory.RecallAsync("lesson", id, default));
        store.UpdatedAt = DateTimeOffset.UtcNow;
        store.Instruction = "An unapproved edit";
        Assert.Null(await memory.RecallAsync("lesson", id, default));
        store.Instruction = BusinessReviewMemory.LessonOptions[1];
        store.ApplicableTo = "An unapproved context";
        Assert.Null(await memory.RecallAsync("lesson", id, default));
        await memory.ForgetAsync("lesson", id, default);
        Assert.Equal(1, store.Deletes);
    }

    private sealed class Credential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Assert.Equal("https://ai.azure.com/.default", Assert.Single(requestContext.Scopes));
            return ValueTask.FromResult(new AccessToken("fixture", DateTimeOffset.UtcNow.AddHours(1)));
        }
    }

    private sealed class Store : HttpMessageHandler, IHttpClientFactory
    {
        private const string Endpoint = "https://example.test/api/projects/demo";
        public int Requests { get; private set; }
        public int Deletes { get; private set; }
        public string? Scope { get; private set; }
        public string? Instruction { get; set; }
        public string? ApplicableTo { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

        public BusinessReviewMemory Client() => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["AI_FOUNDRY_PROJECT_ENDPOINT"] = Endpoint + "/" }).Build(), this, new Credential());

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("MemoryStores=V1Preview", Assert.Single(request.Headers.GetValues("Foundry-Features")));
            var suffix = request.Method == HttpMethod.Post ? "" : "/memory-1";
            Assert.Equal($"{Endpoint}/memory_stores/business_review_lessons/items{suffix}?api-version=v1",
                request.RequestUri?.AbsoluteUri);
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(3, body.EnumerateObject().Count());
                Assert.Equal("procedural", body.GetProperty("kind").GetString());
                Scope = body.GetProperty("scope").GetString();
                using var procedure = JsonDocument.Parse(body.GetProperty("content").GetString()!);
                var procedureBody = procedure.RootElement;
                Instruction = procedureBody.GetProperty("instruction").GetString();
                ApplicableTo = procedureBody.GetProperty("applicable_to").GetString();
                Assert.Contains(Instruction, BusinessReviewMemory.LessonOptions);
                Assert.False(string.IsNullOrWhiteSpace(ApplicableTo));
            }
            else if (request.Method == HttpMethod.Delete)
            {
                Deletes++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { memory_id = "memory-1", deleted = true }) };
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (Deletes != 0) return new(HttpStatusCode.NotFound);
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    memory_id = "memory-1", scope = Scope, content = JsonSerializer.Serialize(new
                    {
                        instruction = Instruction, applicable_to = ApplicableTo,
                    }), kind = "procedural",
                    updated_at = UpdatedAt.ToUnixTimeSeconds()
                })
            };
        }
    }
}
