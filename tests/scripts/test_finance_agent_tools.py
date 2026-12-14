"""Offline contract checks for the hosted AI Finance Manager (finance-agent/)."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
AGENT = ROOT / "finance-agent/src/finance-agent"
PROGRAM = AGENT / "Program.cs"
AUTHENTICATION = AGENT / "McpServiceAuthentication.cs"
REGISTRY = ROOT / "api-mcp/AdventureWorks/Auth/ToolAuthorizationPolicy.cs"
SCOPES = ROOT / "api-mcp/AdventureWorks/Auth/OAuthScopes.cs"
SERVICE_POLICY = ROOT / "api-mcp/AdventureWorks/Auth/ServicePrincipalPolicy.cs"

READ_TOOLS = {
    "get_finance_overview", "get_cash_flow", "get_cash_breakdown", "get_working_capital",
    "search_cash_ledger", "get_product_margins", "get_promotion_performance",
    "get_ship_method_costs", "get_store_profitability", "get_payroll_summary",
}
ACTION_TOOLS = {"change_product_list_price", "discontinue_product", "adjust_promotion", "set_store_credit_hold"}


def hosted_lists():
    source = AUTHENTICATION.read_text()
    reads = re.findall(r'"([^"]+)"', re.search(r"ReadTools\s*=\s*\[(.*?)\]", source, re.S).group(1))
    writes = re.findall(r'"([^"]+)"', re.search(
        r'"FullyAutonomous"\s*=>\s*\[\.\.\s*ReadTools,(.*?)\]', source, re.S).group(1))
    scopes = re.findall(r'"([^"]+)"', re.search(r"ReadScopes\s*=\s*\[(.*?)\]", source, re.S).group(1))
    autonomous_scopes = re.findall(r'"([^"]+)"', re.search(
        r'"FullyAutonomous"\s*=>\s*\[\.\.\s*ReadScopes,(.*?)\]', source, re.S).group(1))
    return reads, writes, scopes, autonomous_scopes


class FinanceAgentToolTests(unittest.TestCase):
    def test_mode_tool_lists_and_scopes_follow_the_contract(self):
        reads, writes, scopes, autonomous_scopes = hosted_lists()
        self.assertEqual(len(reads), len(set(reads)))
        self.assertEqual(set(reads), READ_TOOLS)
        self.assertEqual(set(writes), ACTION_TOOLS)
        self.assertNotIn("record_cash_adjustment", reads + writes)
        self.assertEqual(set(scopes), {"mcp.access", "finance.read"})
        self.assertEqual(autonomous_scopes, ["finance.write"])
        self.assertTrue(all(re.fullmatch(r"[a-z]+(?:_[a-z]+)*", name) for name in reads + writes))
        program = PROGRAM.read_text()
        self.assertIn("AllowedTools = McpServiceAuthentication.GetToolsForMode(mode)", program)
        self.assertIn("CreateMcpTool(authorization, mode)", program)
        self.assertIn('name: "finance-agent"', program)

    def test_mode_lines_match_the_functions_message_format(self):
        source = AUTHENTICATION.read_text()
        for line, mode in (("Mode=ReadOnly (1)", "ReadOnly"), ("Mode=ProposePending (2)", "ProposePending"),
                           ("Mode=FullyAutonomous (3)", "FullyAutonomous")):
            self.assertIn(f'"{line}" => "{mode}"', source)
        self.assertNotIn("Guided", source)

    def test_tools_are_registered_with_matching_scopes_and_hosted_profile(self):
        reads, writes, scopes, _ = hosted_lists()
        policies = dict(re.findall(r'new\("([^"]+)",\s*OAuthScopes\.(\w+)', REGISTRY.read_text()))
        scope_values = dict(re.findall(r'public const string (\w+)\s*=\s*"([^"]+)"', SCOPES.read_text()))
        self.assertEqual(set(reads + writes) - policies.keys(), set())
        self.assertTrue(all(scope_values[policies[name]] == "finance.read" for name in reads))
        self.assertTrue(all(scope_values[policies[name]] == "finance.write" for name in writes))

        block = re.search(r"private static readonly Policy HostedFinance = new\((.*?)\n\s*\}\);",
                          SERVICE_POLICY.read_text(), re.S)
        self.assertIsNotNone(block, "api-mcp must define the HostedFinance service profile")
        self.assertEqual(set(re.findall(r'"([^"]+)"', block.group(1))), set(reads + writes))
        self.assertEqual({scope_values[name] for name in re.findall(r"OAuthScopes\.(\w+)", block.group(1))},
                         set(scopes) | {"finance.write"})

    def test_instructions_use_wire_names_and_the_response_contract(self):
        instructions = PROGRAM.read_text().split('const string instructions = """', 1)[1].split('""";', 1)[0]
        for name in READ_TOOLS - {"search_cash_ledger"} | ACTION_TOOLS:
            self.assertIn(name, instructions)
        self.assertNotIn("record_cash_adjustment", instructions)
        for field in ("findingsSummary", "rootCauses", "toolsUsed", "actionsExecuted", "recommendedActions",
                      "impactUsd", "estimatedImpactUsd", "handoff", "advisory", "hr-agent",
                      "newListPrice", "specialOfferId", "newDiscountPct", "endNow", "creditHold", "reason"):
            self.assertIn(field, instructions)
        self.assertIn("0.5x–2x", instructions)
        self.assertIn('{"error":{"code":"tool_failure"}}', instructions)
        for name in ("GetFinanceOverview", "ChangeProductListPrice", "AdjustPromotion"):
            self.assertNotIn(name, instructions)

    def test_hosted_service_is_declared_like_the_manufacturing_agent(self):
        manifest = (ROOT / "azure.yaml").read_text()
        service = manifest.split("    finance-agent:\n", 1)[1].split("\n    mcp-inspector:", 1)[0]
        self.assertIn("project: ./finance-agent/src/finance-agent", service)
        self.assertIn("host: azure.ai.agent", service)
        self.assertIn("entryPoint: finance-agent.dll", service)
        self.assertIn("value: ${MCP_SERVICE_URL}", service)
        self.assertIn("name: finance-agent", service)
        self.assertIn('<AssemblyName>finance-agent</AssemblyName>', (AGENT / "finance-agent.csproj").read_text())
        self.assertIn('ENTRYPOINT ["dotnet", "finance-agent.dll"]', (AGENT / "Dockerfile").read_text())


if __name__ == "__main__":
    unittest.main()
