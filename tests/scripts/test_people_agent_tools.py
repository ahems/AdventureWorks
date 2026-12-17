"""Offline contract checks for the hosted AI HR Assistant (people-agent/)."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
AGENT = ROOT / "people-agent/src/people-agent"
PROGRAM = AGENT / "Program.cs"
AUTHENTICATION = AGENT / "McpServiceAuthentication.cs"
REGISTRY = ROOT / "api-mcp/AdventureWorks/Auth/ToolAuthorizationPolicy.cs"
SCOPES = ROOT / "api-mcp/AdventureWorks/Auth/OAuthScopes.cs"
SERVICE_POLICY = ROOT / "api-mcp/AdventureWorks/Auth/ServicePrincipalPolicy.cs"
MANUFACTURING_AUTHENTICATION = ROOT / "manufacturing-agent/mcp-tools/src/mcp-tools/McpServiceAuthentication.cs"
MANUFACTURING_PROGRAM = ROOT / "manufacturing-agent/mcp-tools/src/mcp-tools/Program.cs"

PEOPLE_READ_TOOLS = {
    "get_people_overview", "search_employees", "get_employee_profile", "get_org_chart",
    "get_timecard_exceptions", "get_time_off_calendar", "get_staffing_coverage",
    "get_qualified_available_staff", "get_recruiting_pipeline", "get_compensation_summary",
}
READ_TOOLS = PEOPLE_READ_TOOLS | {"get_payroll_summary", "get_finance_overview", "get_manufacturing_workforce"}
READ_SCOPES = {"mcp.access", "people.read", "people.pay.read", "finance.read", "manufacturing.read"}
MODE_TOOLS = {
    "ReadOnly": READ_TOOLS,
    "ProposePending": READ_TOOLS | {"draft_roster_assignments"},
    "FullyAutonomous": READ_TOOLS | {"draft_roster_assignments", "publish_roster_drafts", "approve_clean_timecards"},
}
MODE_SCOPES = {
    "ReadOnly": READ_SCOPES,
    "ProposePending": READ_SCOPES | {"people.write"},
    "FullyAutonomous": READ_SCOPES | {"people.write"},
}


def strings(text):
    return re.findall(r'"([^"]+)"', text)


def array(source, name):
    return strings(re.search(rf"{name}\s*=\s*\[(.*?)\]", source, re.S).group(1))


def mode_lists(method, base):
    """Expand the C# mode switch of GetToolsForMode/GetScopesForMode into a set per mode."""
    source = AUTHENTICATION.read_text()
    body = re.search(rf"{method}\(string mode\) =>(.*?)\n\s*\}};", source, re.S).group(1)
    base_values = array(source, base)
    result = {}
    for arm in re.finditer(r'((?:"\w+"(?:\s+or\s+)?)+)\s*=>\s*(\w+|\[[^\]]*\])', body):
        values = arm.group(2)
        expanded = set(base_values) if values == base or f".. {base}" in values else set()
        if values.startswith("["):
            expanded |= set(strings(values))
        for mode in strings(arm.group(1)):
            result[mode] = expanded
    return result


def pay_write_tools():
    """api-mcp tools guarded by people.pay.write (pay changes, payroll approval)."""
    scope_values = dict(re.findall(r'public const string (\w+)\s*=\s*"([^"]+)"', SCOPES.read_text()))
    policies = re.findall(r'new\("([^"]+)",\s*OAuthScopes\.(\w+)', REGISTRY.read_text())
    return {tool for tool, scope in policies if scope_values.get(scope) == "people.pay.write"}


class PeopleAgentToolTests(unittest.TestCase):
    def test_mode_tool_lists_and_scopes_follow_the_contract(self):
        tools = mode_lists("GetToolsForMode", "ReadTools")
        scopes = mode_lists("GetScopesForMode", "ReadScopes")
        self.assertEqual(tools, MODE_TOOLS)
        self.assertEqual(scopes, MODE_SCOPES)
        reads = array(AUTHENTICATION.read_text(), "ReadTools")
        self.assertEqual(len(reads), len(set(reads)))
        self.assertTrue(all(re.fullmatch(r"[a-z]+(?:_[a-z]+)*", name) for names in tools.values() for name in names))
        program = PROGRAM.read_text()
        self.assertIn("AllowedTools = McpServiceAuthentication.GetToolsForMode(mode)", program)
        self.assertIn("CreateMcpTool(authorization, mode)", program)
        self.assertIn('name: "people-agent"', program)

    def test_no_mode_requests_pay_write_tools_or_scope(self):
        source = AUTHENTICATION.read_text()
        self.assertNotIn("people.pay.write", source)
        forbidden = pay_write_tools() | {"propose_pay_change", "approve_payroll", "change_pay", "record_cash_adjustment"}
        for mode, tools in mode_lists("GetToolsForMode", "ReadTools").items():
            with self.subTest(mode=mode):
                self.assertEqual(tools & forbidden, set())
                self.assertFalse(any("pay_change" in tool or "payroll_run" in tool for tool in tools))

    def test_mode_lines_are_parsed_fail_closed(self):
        source = AUTHENTICATION.read_text()
        for mode, number in (("ReadOnly", 1), ("ProposePending", 2), ("FullyAutonomous", 3)):
            self.assertIn(f'"Mode={mode}" or "Mode={mode} ({number})" => "{mode}"', source)
        self.assertIn("exactly one mode", source)
        self.assertIn("missing a recognized mode", source)
        self.assertIn('_ => throw new ArgumentOutOfRangeException(nameof(mode), "Unknown people agent mode.")', source)

    def test_tools_are_registered_with_matching_scopes_and_hosted_profile(self):
        scope_values = dict(re.findall(r'public const string (\w+)\s*=\s*"([^"]+)"', SCOPES.read_text()))
        policies = dict(re.findall(r'new\("([^"]+)",\s*OAuthScopes\.(\w+)', REGISTRY.read_text()))
        tools = MODE_TOOLS["FullyAutonomous"]
        self.assertEqual(tools - policies.keys(), set())
        for tool in tools:
            with self.subTest(tool=tool):
                self.assertIn(scope_values[policies[tool]], MODE_SCOPES["FullyAutonomous"])

        block = re.search(r"private static readonly Policy HostedPeople = new\((.*?)\n\s*\}\);",
                          SERVICE_POLICY.read_text(), re.S)
        self.assertIsNotNone(block, "api-mcp must define the HostedPeople service profile")
        self.assertEqual(set(strings(block.group(1))), tools)
        self.assertEqual({scope_values[name] for name in re.findall(r"OAuthScopes\.(\w+)", block.group(1))},
                         MODE_SCOPES["FullyAutonomous"])

    def test_instructions_cover_rules_privacy_modes_and_the_output_contract(self):
        instructions = PROGRAM.read_text().split('const string instructions = """', 1)[1].split('""";', 1)[0]
        for name in MODE_TOOLS["FullyAutonomous"]:
            self.assertIn(name, instructions)
        for rule in ("8 hours", "40 hours", "10 hours rest", "6 consecutive", "qualified", "approved leave",
                     "same shift", "cross-shift", "Overtime", "temporary reassignment", "Hiring advice",
                     "advisory", "come from a tool", "ReadOnly", "ProposePending", "FullyAutonomous"):
            self.assertIn(rule, instructions)
        for protected in ("age", "gender", "marital status", "birth date", "national ID"):
            self.assertIn(protected, instructions)
        for field in ('"summary"', '"findings"', '"humanAttention"', '"proposals"', '"handoffs"',
                      '"estimatedCostImpactUsd"', '"handoff"', '"rosterIds"', '"targetAgent"',
                      "roster_assignment", "approve_timecards", "time_off_decision", "pay_adjustment",
                      "transfer", "hiring_request", '"finance-agent"', "proposedRate"):
            self.assertIn(field, instructions)
        self.assertIn('{"error":{"code":"tool_failure"}}', instructions)

    def test_hosted_service_is_declared_like_the_finance_agent(self):
        manifest = (ROOT / "azure.yaml").read_text()
        service = manifest.split("    people-agent:\n", 1)[1].split("\ninfra:", 1)[0]
        self.assertIn("project: ./people-agent/src/people-agent", service)
        self.assertIn("host: azure.ai.agent", service)
        self.assertIn("entryPoint: people-agent.dll", service)
        self.assertIn("value: ${MCP_SERVICE_URL}", service)
        self.assertIn("displayName: AI HR Assistant", service)
        self.assertIn("name: people-agent", service)
        self.assertIn("<AssemblyName>people-agent</AssemblyName>", (AGENT / "people-agent.csproj").read_text())
        self.assertIn('ENTRYPOINT ["dotnet", "people-agent.dll"]', (AGENT / "Dockerfile").read_text())
        postup = (ROOT / "scripts/hooks/postup.sh").read_text()
        self.assertIn('get_azd_value "AGENT_PEOPLE_AGENT_RESPONSES_ENDPOINT"', postup)
        self.assertIn("azd deploy people-agent --no-prompt", postup)

    def test_manufacturing_agent_reads_staffing_coverage_without_hr_writes(self):
        source = MANUFACTURING_AUTHENTICATION.read_text()
        self.assertIn("get_staffing_coverage", array(source, "ReadTools"))
        self.assertIn("people.read", array(source, "ReadScopes"))
        self.assertNotIn("people.write", source)
        instructions = MANUFACTURING_PROGRAM.read_text()
        self.assertIn('"reason": "labour:', instructions)
        self.assertIn('"suggestedAction": "HR Assistant notified"', instructions)


if __name__ == "__main__":
    unittest.main()
