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

    [Theory]
    [InlineData(null, new[] { "gap" })]
    [InlineData("over", new[] { "over" })]
    [InlineData("all", new[] { "gap", "ok", "over" })]
    public async Task Staffing_coverage_returns_gap_cells_unless_asked_for_more(string? status, string[] expected)
    {
        var (tools, _) = Create(HttpStatusCode.OK,
            """{"from":"2026-12-21","to":"2026-12-25","gaps":1,"cells":[{"status":"gap"},{"status":"ok"},{"status":"over"}]}""");

        using var doc = JsonDocument.Parse(await tools.get_staffing_coverage("2026-12-21", "2026-12-25", status));

        Assert.Equal(expected, doc.RootElement.GetProperty("cells").EnumerateArray()
            .Select(c => c.GetProperty("status").GetString()).ToArray());
        Assert.Equal(1, doc.RootElement.GetProperty("gaps").GetInt32());
    }

    [Fact]
    public void Staffing_coverage_puts_the_largest_shortfalls_first_and_caps_the_cells()
    {
        var cells = string.Join(",", Enumerable.Range(1, PeopleService.MaxCoverageCells + 5)
            .Select(i => $$"""{"status":"gap","required":{{i}},"rostered":0,"draft":0}"""));

        using var doc = JsonDocument.Parse(PeopleService.FilterCoverage($$"""{"gaps":45,"cells":[{{cells}}]}""", null));

        var required = doc.RootElement.GetProperty("cells").EnumerateArray()
            .Select(c => c.GetProperty("required").GetInt32()).ToArray();
        Assert.Equal(PeopleService.MaxCoverageCells, required.Length);
        Assert.Equal(PeopleService.MaxCoverageCells + 5, required[0]);
        Assert.Equal(5, doc.RootElement.GetProperty("omittedCells").GetInt32());
    }

    [Fact]
    public void Qualified_staff_keeps_the_best_eligible_candidates_and_counts_ineligible_reasons()
    {
        var eligible = Enumerable.Range(1, 12).Select(i =>
            $$"""{"businessEntityId":{{i}},"fullName":"Name {{i}}","qualificationLevel":3,"eligible":true,"reasons":[]}""");
        var ineligible = new[]
        {
            """{"businessEntityId":90,"eligible":false,"reasons":["on leave"]}""",
            """{"businessEntityId":91,"eligible":false,"reasons":["on leave","rest rule"]}""",
        };

        using var doc = JsonDocument.Parse(PeopleService.CompactCandidates(
            $$"""{"items":[{{string.Join(",", eligible.Concat(ineligible))}}]}"""));

        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(1, PeopleService.MaxEligibleCandidates),
            items.Select(i => i.GetProperty("businessEntityId").GetInt32()));
        Assert.False(items[0].TryGetProperty("fullName", out _));
        Assert.Equal(12, doc.RootElement.GetProperty("eligibleCount").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("ineligibleReasons").GetProperty("on leave").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("ineligibleReasons").GetProperty("rest rule").GetInt32());
    }

    [Fact]
    public void Employee_profile_keeps_only_the_latest_compact_timecards()
    {
        var cards = string.Join(",", Enumerable.Range(1, 10)
            .Select(i => $$"""{"timecardId":{{i}},"workDate":"2026-12-{{i:00}}","clockIn":"x","decidedBy":"y","status":"Approved"}"""));

        using var doc = JsonDocument.Parse(PeopleService.CompactProfile($$"""{"businessEntityId":1,"recentTimecards":[{{cards}}]}"""));

        var kept = doc.RootElement.GetProperty("recentTimecards").EnumerateArray().ToArray();
        Assert.Equal(PeopleService.ProfileRecentTimecards, kept.Length);
        Assert.Equal(1, kept[0].GetProperty("timecardId").GetInt32());
        Assert.False(kept[0].TryGetProperty("decidedBy", out _));
    }

    [Fact]
    public async Task Staffing_coverage_can_embed_candidates_for_the_largest_gaps_in_one_tool_call()
    {
        var candidates = string.Join(",", Enumerable.Range(1, 8)
            .Select(i => $$"""{"businessEntityId":{{i}},"eligible":true,"reasons":[]}"""));
        var (tools, handler) = Create(HttpStatusCode.OK, $$"""{"items":[{{candidates}}]}""");
        var cells = string.Join(",", Enumerable.Range(1, PeopleService.CandidateGapCells + 2).Select(i =>
            $$"""{"workDate":"2026-12-22","departmentId":7,"locationId":20,"shiftId":2,"required":{{i}},"rostered":0,"draft":0,"status":"gap"}"""));
        handler.Responses.Enqueue((HttpStatusCode.OK, $$"""{"gaps":8,"cells":[{{cells}}]}"""));

        using var doc = JsonDocument.Parse(await tools.get_staffing_coverage("2026-12-21", "2026-12-25", null, candidates: true));

        var withCandidates = doc.RootElement.GetProperty("cells").EnumerateArray()
            .Where(c => c.TryGetProperty("candidates", out _)).ToArray();
        Assert.Equal(PeopleService.CandidateGapCells, withCandidates.Length);
        Assert.Equal(PeopleService.EmbeddedCandidates,
            withCandidates[0].GetProperty("candidates").GetProperty("items").GetArrayLength());
        Assert.Equal(8, withCandidates[0].GetProperty("candidates").GetProperty("eligibleCount").GetInt32());
        Assert.Equal(PeopleService.CandidateGapCells, handler.Paths.Count(p => p.EndsWith("/staffing/candidates")));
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
