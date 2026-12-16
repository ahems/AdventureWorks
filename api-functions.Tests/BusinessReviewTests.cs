using System.Net;
using System.Text.Json;
using ApiFunctions.Auth;
using api_functions.Models;
using api_functions.Services;
using Xunit;

namespace ApiFunctions.Tests;

public class BusinessReviewTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly ReviewActor Executive = new("Executive", "ken", true, true, true, true);
    private static readonly ReviewActor Hr = new("People", "paula", true, false, false, false);
    private static readonly ReviewActor Finance = new("Finance", "wendy", true, false, false, false);
    private static readonly StartReview Request = new("Cost comparison", new(2026, 1, 1), new(2026, 1, 31), ["People"]);
    private static readonly ReviewPolicy[] Consent = [new("Executive", "People")];

    [Fact]
    public void Revision_consent_simulation_and_endorsement_are_separate_authorities()
    {
        var review = BusinessReview.Create(Executive, Request, Now);
        var authorize = new ReviewAction(1, "authorize");
        Assert.Throws<ReviewError>(() => review.Decide(Executive with { Approve = false }, authorize, Consent, Now));
        review.Decide(Executive, authorize, Consent, Now);
        Assert.Equal("AwaitingConsent", review.Status);
        Assert.Equal(HttpStatusCode.Conflict, Assert.Throws<ReviewError>(() => review.Decide(Executive, authorize, Consent, Now)).Status);
        Assert.Throws<ReviewError>(() => review.Decide(Finance, new(2, "accept", "People"), Consent, Now));
        review.Decide(Hr, new(2, "accept", "People"), Consent, Now);
        Assert.Equal("Queued", review.Status);
        Assert.True(review.Tasks.Single().Consent);
        review.Status = "Ready";
        review.Tasks = [new("People", "Reported")];
        review.IdentifiedCostUsd = 200;
        review.Decide(Executive, new(3, "simulate"), Consent, Now);
        Assert.Equal(10m, review.SimulatedUsd);
        Assert.Null(review.ActualUsd);
        review.Decide(Executive, new(4, "endorse", AmountUsd: 7), Consent, Now);
        Assert.Equal("AwaitingDecision", review.Tasks.Single().Status);
        Assert.Throws<ReviewError>(() => review.Decide(Executive, new(5, "accept", "People"), Consent, Now));
        review.Decide(Hr, new(5, "accept", "People"), Consent, Now);
        Assert.Equal("Completed", review.Status);
        review.Decide(Executive, new(6, "measure", AmountUsd: 6), Consent, Now);
        Assert.Equal(6m, review.ActualUsd);
    }

    [Fact]
    public void Disabled_automatic_expired_and_cancelled_work_cannot_run()
    {
        var review = BusinessReview.Create(Finance, Request, Now);
        Assert.Throws<ReviewError>(() => review.Decide(Finance, new(1, "authorize"), [new("Finance", "People", "Disabled")], Now));
        Assert.Throws<ReviewError>(() => review.Decide(Finance, new(1, "authorize"), [new("Finance", "People")], Now.AddDays(1)));
        review.Decide(Finance, new(1, "cancel"), [], Now);
        Assert.Throws<ReviewError>(() => review.Decide(Finance, new(2, "authorize"), [new("Finance", "People")], Now));
        var auto = BusinessReview.Create(Finance, Request, Now, automaticId: Guid.NewGuid());
        Assert.Throws<ReviewError>(() => auto.Decide(Finance, new(1, "authorize"), [new("Finance", "People")], Now));
    }

    [Fact]
    public void Trace_and_department_views_do_not_disclose_other_findings_or_actor_ids()
    {
        var review = BusinessReview.Create(Executive, Request with { Departments = ["People", "Finance"] }, Now);
        review.Report = "board finding";
        review.Tasks = [new("Finance", "Reported", "finance finding"), new("People", "Reported", "staff finding")];
        var tech = ReviewActor.Resolve(new FunctionUser
        {
            SubjectId = "jean", IsAuthenticated = true, Category = UserCategories.Employee, Roles = ["it-admin"],
            Scopes = new HashSet<string> { FunctionScopes.CollaborationRead, FunctionScopes.CollaborationDiagnostics }
        });
        var diagnostic = JsonSerializer.Serialize(review.Project(tech));
        Assert.DoesNotContain("finding", diagnostic);
        Assert.DoesNotContain("Cost comparison", diagnostic);
        Assert.DoesNotContain("\"ken\"", diagnostic);
        var hr = JsonSerializer.Serialize(review.Project(Hr));
        Assert.Contains("staff finding", hr);
        Assert.DoesNotContain("finance finding", hr);
        Assert.DoesNotContain("board finding", hr);
        Assert.Throws<ReviewError>(() => BusinessReview.Create(tech, Request, Now));
    }

    [Fact]
    public void Worst_case_escaped_output_round_trips_in_bounded_table_properties()
    {
        var review = BusinessReview.Create(Executive, Request with { Departments = ["Finance", "Manufacturing", "People"] }, Now);
        review.Plan = review.Report = new string('>', 3000);
        review.Tasks = review.Tasks.Select(t => t with { Summary = new string('<', 800), Recommendation = new string('>', 800) }).ToArray();
        var row = BusinessReviewService.Row("reviews", "test", review);
        var bodies = row.Select(pair => pair.Value).OfType<byte[]>().ToArray();
        Assert.True(bodies.Length > 1);
        Assert.All(bodies, bytes => Assert.InRange(bytes.Length, 1, 65536));
        var restored = BusinessReviewService.Read<BusinessReview>(row);
        Assert.Equal(review.Tasks, restored.Tasks);
        Assert.Equal(review.Report, restored.Report);
    }

    [Fact]
    public void Department_must_refer_a_case_before_the_advisor_can_follow_up()
    {
        var source = BusinessReview.Create(Finance, Request, Now);
        source.Status = "Completed";
        var followUp = Request with { ParentId = source.Id };
        Assert.Throws<ReviewError>(() => BusinessReview.Create(Executive, followUp, Now, source));
        Assert.Throws<ReviewError>(() => source.Decide(Hr, new(1, "escalate"), [], Now));
        source.Decide(Finance, new(1, "escalate"), [], Now);
        var next = BusinessReview.Create(Executive, followUp, Now, source);
        Assert.Equal("AwaitingApproval", next.Status);
        Assert.Throws<ReviewError>(() => BusinessReview.Create(Executive, followUp with { From = Request.From.AddDays(-2) }, Now, source));
    }

    [Fact]
    public void Followups_cannot_expand_scope_or_run_past_the_six_call_budget()
    {
        var input = Request with { Departments = ["People", "Finance", "Manufacturing"] };
        var first = BusinessReview.Create(Executive, input, Now);
        first.Status = "Ready";
        var second = BusinessReview.Create(Executive, input with { ParentId = first.Id }, Now, first);
        second.Status = "Ready";
        Assert.Throws<ReviewError>(() => BusinessReview.Create(Executive, Request with { ParentId = second.Id }, Now, second));
        var narrow = BusinessReview.Create(Executive, Request, Now);
        narrow.Status = "Partial";
        Assert.Throws<ReviewError>(() => BusinessReview.Create(Executive, input with { ParentId = narrow.Id }, Now, narrow));
    }

    [Fact]
    public void Missing_or_unpriced_observations_are_not_zero_cost_evidence()
    {
        var review = BusinessReview.Create(Executive, Request, Now);
        var metrics = new Dictionary<string, decimal> { ["hourlyTimecards"] = 0, ["overtimePremiumCostUsd"] = 0, ["unpricedOvertimeHours"] = 0 };
        Assert.Null(ReviewAgentClient.Cost(review, "People", metrics));
        metrics["hourlyTimecards"] = 10;
        Assert.Equal(0, ReviewAgentClient.Cost(review, "People", metrics)!.AmountUsd);
        metrics["unpricedOvertimeHours"] = 1;
        Assert.Null(ReviewAgentClient.Cost(review, "People", metrics));
    }

    [Fact]
    public void A2a_checks_json_rpc_errors_and_both_correlation_ids()
    {
        var reply = new
        {
            jsonrpc = "2.0", id = "case-People",
            result = new { message = new
            {
                contextId = "case", messageId = "reply", role = "ROLE_AGENT",
                parts = new[] { new { text = """{"summary":"Aggregate","recommendation":"Verify coverage"}""" } },
                metadata = new { usage = new { total_tokens = 33 } }
            }}
        };
        var rpc = JsonSerializer.SerializeToElement(reply);
        Assert.Equal(33, ReviewAgentClient.Parse(rpc, "case", "People", 17).Tokens);
        Assert.Throws<InvalidDataException>(() => ReviewAgentClient.Parse(rpc, "case", "Finance", 17));
        Assert.Throws<InvalidDataException>(() => ReviewAgentClient.Parse(
            JsonSerializer.SerializeToElement(reply with { id = "other-People" }), "other", "People", 17));
        Assert.Throws<InvalidDataException>(() => ReviewAgentClient.Parse(
            JsonSerializer.SerializeToElement(new { error = new { code = -32603 } }), "case", "People", 17));
    }
}
