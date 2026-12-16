using System.Net;
using System.Text;
using System.Text.Json;
using AdventureWorks.Services;
using AdventureWorks.Tools;
using Xunit;

namespace AdventureWorks.Tests;

public sealed class PeopleServiceTests
{
    [Fact]
    public void Functions_service_token_carries_people_scopes_but_never_pay_write()
    {
        var scopes = AdventureWorks.Auth.FunctionsServiceTokenHandler.ServiceScopes;
        Assert.Contains(AdventureWorks.Auth.OAuthScopes.PeopleRead, scopes);
        Assert.Contains(AdventureWorks.Auth.OAuthScopes.PeoplePayRead, scopes);
        Assert.Contains(AdventureWorks.Auth.OAuthScopes.PeopleWrite, scopes);
        Assert.DoesNotContain(AdventureWorks.Auth.OAuthScopes.PeoplePayWrite, scopes);
    }

    [Fact]
    public async Task Employee_profile_never_returns_sensitive_or_protected_attributes()
    {
        var (tools, handler) = Create(HttpStatusCode.OK, """
            {"businessEntityId":42,"fullName":"Pat Example","jobTitle":"Production Technician - WC20",
             "Gender":"F","birthDate":"1980-01-01",
             "sensitive":{"nationalIdMasked":"•••••1234","birthDate":"1980-01-01","maritalStatus":"M","gender":"F"},
             "history":[{"department":"Production","maritalStatus":"S"}],
             "pay":{"currentRate":25.0,"payFrequency":2}}
            """);

        var result = await tools.get_employee_profile(42);

        Assert.Equal("/api/people/employees/42", Assert.Single(handler.Paths));
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.Equal("Pat Example", root.GetProperty("fullName").GetString());
        Assert.Equal(25.0m, root.GetProperty("pay").GetProperty("currentRate").GetDecimal());
        foreach (var forbidden in new[] { "sensitive", "nationalId", "birthDate", "maritalStatus", "gender", "1234", "1980" })
            Assert.DoesNotContain(forbidden, result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Draft_roster_assignments_reports_created_and_rejected_items_per_call()
    {
        var (tools, handler) = Create(HttpStatusCode.OK, """{"rosterId":7,"status":"Draft","source":"AI"}""");
        handler.Responses.Enqueue((HttpStatusCode.OK, """{"rosterId":7,"status":"Draft","source":"AI"}"""));
        handler.Responses.Enqueue((HttpStatusCode.BadRequest,
            """{"error":"Assignment rejected.","reasons":["rest < 10h"]}"""));

        var result = await tools.draft_roster_assignments(
        [
            new RosterDraftRequest(10, "2026-12-16", 2, 7, 50),
            new RosterDraftRequest(11, "2026-12-16", 2, 7),
        ], "run-1", "proposal-1");

        Assert.Equal(2, handler.Bodies.Count);
        using var first = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("create", first.RootElement.GetProperty("action").GetString());
        Assert.Equal("AI", first.RootElement.GetProperty("source").GetString());
        Assert.Equal("run-1", first.RootElement.GetProperty("agentRunId").GetString());
        using var document = JsonDocument.Parse(result);
        Assert.Equal(1, document.RootElement.GetProperty("createdCount").GetInt32());
        var rejected = Assert.Single(document.RootElement.GetProperty("rejected").EnumerateArray());
        Assert.Equal(11, rejected.GetProperty("businessEntityId").GetInt32());
        Assert.Equal("rest < 10h", Assert.Single(rejected.GetProperty("reasons").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Draft_roster_assignments_rejects_more_than_fifty_items_without_calling_functions()
    {
        var (tools, handler) = Create(HttpStatusCode.OK, "{}");
        var items = Enumerable.Range(1, PeopleService.MaxRosterDrafts + 1)
            .Select(id => new RosterDraftRequest(id, "2026-12-16", 1, 7)).ToArray();

        var result = await tools.draft_roster_assignments(items, "run-1");

        Assert.Contains("At most 50", result);
        Assert.Empty(handler.Paths);
    }

    private static (PeopleMcpTools Tools, Handler Handler) Create(HttpStatusCode status, string body)
    {
        var handler = new Handler(status, body);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://functions.example.test/") };
        return (new PeopleMcpTools(new PeopleService(http)), handler);
    }

    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<string> Bodies { get; } = [];
        public Queue<(HttpStatusCode Status, string Body)> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            var (code, text) = Responses.Count > 0 ? Responses.Dequeue() : (status, body);
            return new HttpResponseMessage(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }
}
