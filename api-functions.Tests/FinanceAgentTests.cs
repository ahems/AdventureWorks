using System.Text.Json;
using api_functions.Functions;
using api_functions.Models;
using api_functions.Services;
using Xunit;

namespace ApiFunctions.Tests;

public class FinanceAgentTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ── Config validation and trigger decisions ──────────────────────────────

    [Fact]
    public void Config_update_accepts_mode_and_thresholds()
    {
        Assert.True(FinanceAgentConfigService.TryParseUpdate(
            Json("""{"mode":4,"autoShutoffHours":12,"cashFloorUsd":250000.555,"minRunwayDays":14,"cooldownHours":2}"""),
            out var update, out var error));
        Assert.Null(error);
        Assert.Equal(new FinanceAgentConfigService.ConfigUpdate(FinanceAgentMode.Guided, 12, 250000.56m, 14, 2), update);
    }

    [Theory]
    [InlineData("""{"autoShutoffHours":1}""")]
    [InlineData("""{"mode":"2"}""")]
    [InlineData("""{"mode":5}""")]
    [InlineData("""{"mode":2,"autoShutoffHours":73}""")]
    [InlineData("""{"mode":2,"minRunwayDays":0}""")]
    [InlineData("""{"mode":2,"cooldownHours":49}""")]
    [InlineData("""{"mode":2,"cashFloorUsd":-1}""")]
    [InlineData("""{"mode":2,"cashFloorUsd":"100"}""")]
    [InlineData("[]")]
    public void Config_update_rejects_invalid_bodies(string body)
    {
        Assert.False(FinanceAgentConfigService.TryParseUpdate(Json(body), out var update, out var error));
        Assert.Null(update);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData(99, 0, 100, 7, "cash-floor")]
    [InlineData(1000, -200, 0, 7, "runway")]     // 5 days of runway
    [InlineData(1400, -200, 0, 7, null)]         // exactly 7 days
    [InlineData(1000, 500, 0, 7, null)]          // cash growing
    [InlineData(1000, 0, 0, 7, null)]
    [InlineData(-10, 0, 0, 7, "cash-floor")]
    public void Trigger_fires_below_the_cash_floor_or_runway(
        double cash, double net24h, double floor, int minRunwayDays, string? expected) =>
        Assert.Equal(expected, FinanceAgentConfigService.EvaluateTrigger(
            (decimal)cash, (decimal)net24h, (decimal)floor, minRunwayDays));

    [Fact]
    public void Cooldown_elapses_after_the_configured_hours()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(FinanceAgentConfigService.CooldownElapsed(Config(null), now));
        Assert.False(FinanceAgentConfigService.CooldownElapsed(Config(now.AddHours(-5)), now));
        Assert.True(FinanceAgentConfigService.CooldownElapsed(Config(now.AddHours(-6)), now));

        static FinanceAgentConfig Config(DateTimeOffset? last) =>
            new(FinanceAgentMode.ReadOnly, null, 0m, 7, 6, last);
    }

    [Fact]
    public void Effective_config_reports_off_after_auto_shutoff_and_defaults_invalid_thresholds()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = FinanceAgentConfigService.Effective(new FinanceAgentConfigEntity
        {
            Mode = (int)FinanceAgentMode.FullyAutonomous, AutoShutoffAt = now.AddMinutes(-1),
            MinRunwayDays = 0, CooldownHours = 99, CashFloorUsd = double.NaN,
        }, now);
        Assert.Equal(FinanceAgentMode.Off, expired.Mode);
        Assert.Null(expired.AutoShutoffAt);
        Assert.Equal(FinanceAgentConfigEntity.DefaultMinRunwayDays, expired.MinRunwayDays);
        Assert.Equal(FinanceAgentConfigEntity.DefaultCooldownHours, expired.CooldownHours);
        Assert.Equal(FinanceAgentConfigEntity.DefaultCashFloorUsd, expired.CashFloorUsd);

        var active = FinanceAgentConfigService.Effective(new FinanceAgentConfigEntity
        {
            Mode = (int)FinanceAgentMode.Guided, AutoShutoffAt = now.AddHours(1),
        }, now);
        Assert.Equal(FinanceAgentMode.Guided, active.Mode);
        Assert.NotNull(active.AutoShutoffAt);
    }

    [Fact]
    public void Config_dto_matches_the_autonomy_guard_contract()
    {
        var shutoff = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var json = JsonSerializer.Serialize(FinanceAgentConfigFunctions.ToDto(
            new FinanceAgentConfig(FinanceAgentMode.ProposePending, shutoff, 1000m, 7, 6, null)), FinanceAgentHttp.Json);
        var root = Json(json);
        Assert.Equal(
            ["mode", "modeLabel", "isAgentActive", "autoShutoffAt", "cashFloorUsd", "minRunwayDays", "cooldownHours", "lastTriggeredAt"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(2, root.GetProperty("mode").GetInt32());
        Assert.Equal("ProposePending", root.GetProperty("modeLabel").GetString());
        Assert.True(root.GetProperty("isAgentActive").GetBoolean());
        Assert.Equal(shutoff.ToString("O"), root.GetProperty("autoShutoffAt").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lastTriggeredAt").ValueKind);
    }

    // ── Proposal validation ───────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"kind":"change_product_list_price","title":"t","parameters":{"productId":680,"newListPrice":1499.99}}""", "change_product_list_price")]
    [InlineData("""{"kind":"discontinue_product","title":"t","parameters":{"productId":680,"reason":"Loss maker"}}""", "discontinue_product")]
    [InlineData("""{"kind":"adjust_promotion","title":"t","parameters":{"specialOfferId":2,"newDiscountPct":0.1}}""", "adjust_promotion")]
    [InlineData("""{"kind":"adjust_promotion","title":"t","parameters":{"specialOfferId":2,"endNow":true}}""", "adjust_promotion")]
    [InlineData("""{"kind":"set_store_credit_hold","title":"t","parameters":{"storeId":292,"creditHold":true}}""", "set_store_credit_hold")]
    public void Valid_executable_actions_become_executable_proposals(string json, string kind)
    {
        var recommendation = FinanceProposalValidator.Validate(Json(json))!;
        Assert.True(recommendation.Executable);
        Assert.Equal(kind, recommendation.Kind);
        Assert.Null(recommendation.Handoff);
        var parameters = Json(recommendation.ParametersJson!);
        Assert.False(string.IsNullOrWhiteSpace(parameters.GetProperty("reason").GetString()));
    }

    [Theory]
    [InlineData("""{"kind":"raise_salaries","title":"Review pay"}""")]
    [InlineData("""{"kind":"change_product_list_price","title":"t"}""")]
    [InlineData("""{"kind":"change_product_list_price","title":"t","parameters":{"productId":680}}""")]
    [InlineData("""{"kind":"change_product_list_price","title":"t","parameters":{"productId":-1,"newListPrice":10}}""")]
    [InlineData("""{"kind":"change_product_list_price","title":"t","parameters":{"productId":680,"newListPrice":-5}}""")]
    [InlineData("""{"kind":"change_product_list_price","title":"t","parameters":{"productId":680,"newListPrice":10,"sql":"drop"}}""")]
    [InlineData("""{"kind":"adjust_promotion","title":"t","parameters":{"specialOfferId":2,"newDiscountPct":5}}""")]
    [InlineData("""{"kind":"set_store_credit_hold","title":"t","parameters":{"storeId":292,"creditHold":"yes"}}""")]
    [InlineData("""{"kind":"discontinue_product","title":"t","parameters":{"productId":680},"handoff":"hr-agent"}""")]
    [InlineData("""{"kind":"advisory","title":"Renegotiate supplier terms","parameters":{"vendorId":1}}""")]
    public void Unknown_or_invalid_actions_become_advisory(string json)
    {
        var recommendation = FinanceProposalValidator.Validate(Json(json))!;
        Assert.False(recommendation.Executable);
        Assert.Equal(FinanceProposalEntity.Advisory, recommendation.Kind);
        Assert.Null(recommendation.ParametersJson);
    }

    [Fact]
    public void Recommendations_without_a_title_are_dropped_and_handoffs_are_kept()
    {
        var recommendations = FinanceProposalValidator.ParseRecommendations(Json("""
            {"recommendedActions":[
              {"kind":"advisory","rationale":"no title"},
              {"kind":"advisory","title":"Hiring freeze","handoff":"HR-Agent","estimatedImpactUsd":12345.678},
              "not an object"
            ]}
            """));
        var only = Assert.Single(recommendations);
        Assert.Equal("hr-agent", only.Handoff);
        Assert.Equal(12345.68m, only.EstimatedImpactUsd);
    }

    // ── Hosted agent contract ─────────────────────────────────────────────────

    [Fact]
    public void Response_is_parsed_into_findings_root_causes_actions_and_recommendations()
    {
        var findings = JsonSerializer.Serialize(new
        {
            findingsSummary = "Cash fell below the floor.",
            rootCauses = new object[] { new { title = "Payroll", detail = "Monthly run", evidence = "ledger", impactUsd = -120000.456 } },
            toolsUsed = new[] { "get_finance_overview", "bad tool name!" },
            actionsExecuted = new object[] { new { tool = "set_store_credit_hold", target = 292, summary = "Held store 292" }, "Legacy text" },
            recommendedActions = new object[]
            {
                new { kind = "change_product_list_price", title = "Raise price", parameters = new { productId = 680, newListPrice = 1500 } },
                new { kind = "advisory", title = "Defer hiring", handoff = "hr-agent" },
            },
        });
        var body = JsonSerializer.Serialize(new
        {
            @object = "response", status = "completed",
            output = new object[]
            {
                new { type = "mcp_call", name = "get_finance_overview", arguments = "{}", output = """{"cashUsd":1}""" },
                new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text = findings } } },
            },
        });

        var result = FinanceAgentQueueTrigger.ParseFinanceAgentResponse(body);

        Assert.Equal("Cash fell below the floor.", result.FindingsSummary);
        var cause = Assert.Single(result.RootCauses);
        Assert.Equal(-120000.46m, cause.ImpactUsd);
        Assert.Equal(["get_finance_overview"], result.ToolsUsed);
        Assert.Equal(new FinanceExecutedAction("set_store_credit_hold", "292", "Held store 292"), result.ActionsExecuted[0]);
        Assert.Equal("Legacy text", result.ActionsExecuted[1].Summary);
        Assert.Equal(2, result.Recommendations.Count);
        Assert.True(result.Recommendations[0].Executable);
        Assert.Contains("get_finance_overview", result.ToolEvidenceJson);

        var attention = FinanceAgentQueueTrigger.AttentionFor(result.Recommendations, []);
        Assert.Equal("hr-agent", Assert.Single(attention).Handoff);
    }

    [Theory]
    [InlineData("""{"status":"failed","error":{"code":"server_error","message":"x"},"output":[]}""")]
    [InlineData("""{"status":"completed","output":[]}""")]
    [InlineData("not json")]
    public void Rejected_responses_are_retried(string body)
    {
        var exception = Assert.ThrowsAny<Exception>(() => FinanceAgentQueueTrigger.ParseFinanceAgentResponse(body));
        Assert.Equal("ManufacturingAgentThrottledException", exception.GetType().Name);
    }

    [Fact]
    public void User_message_follows_the_contract_and_sends_guided_as_propose_pending()
    {
        var message = FinanceAgentQueueTrigger.BuildUserMessage(
            new FinanceAgentQueueMessage("4b1c0b6e-6f0c-4e0e-9a39-6f7d5d7e2c11", "runway", 1234.5m, 1000m),
            FinanceAgentMode.Guided, "https://fn.example/api/finance/agent-runs/x/step");
        Assert.Equal(
            "Financial review requested.\nTrigger=runway\nCashUsd=1234.50\nCashFloorUsd=1000.00\n" +
            "Mode=ProposePending (2)\nRunID=4b1c0b6e-6f0c-4e0e-9a39-6f7d5d7e2c11\n" +
            "StepCallbackUrl=https://fn.example/api/finance/agent-runs/x/step\n", message);
        Assert.Equal(FinanceAgentMode.FullyAutonomous, FinanceAgentQueueTrigger.HostedAgentMode(FinanceAgentMode.FullyAutonomous));
    }

    [Fact]
    public void Hosted_endpoint_must_name_the_finance_agent_in_the_configured_project()
    {
        const string project = "https://demo.services.ai.azure.com/api/projects/demo";
        const string suffix = "/endpoint/protocols/openai/responses?api-version=v1";
        Assert.NotNull(ManufacturingAgentQueueTrigger.ValidateHostedAgentEndpoint(
            project, project + "/agents/finance-agent" + suffix, FinanceAgentQueueTrigger.AgentName));
        Assert.Throws<InvalidOperationException>(() => ManufacturingAgentQueueTrigger.ValidateHostedAgentEndpoint(
            project, project + "/agents/manufacturing-agent" + suffix, FinanceAgentQueueTrigger.AgentName));
        Assert.Throws<InvalidOperationException>(() => ManufacturingAgentQueueTrigger.ValidateHostedAgentEndpoint(
            project, project + "/agents/finance-agent" + suffix, "Finance Agent/.."));
    }

    [Fact]
    public void Server_error_description_names_the_failing_agent()
    {
        Assert.Contains("unhandled exception in the finance agent",
            ManufacturingAgentQueueTrigger.DescribeServerError("boom", FinanceAgentQueueTrigger.AgentLabel));
        Assert.Contains("unhandled exception in the manufacturing agent",
            ManufacturingAgentQueueTrigger.DescribeServerError("boom"));
    }
}
