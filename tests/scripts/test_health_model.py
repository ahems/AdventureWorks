"""Guards the Azure Monitor health model's signal coverage, telemetry role names and cost tier.

Run: python3 -B tests/scripts/test_health_model.py
"""
import json
from pathlib import Path
import re
import shutil
import subprocess
import unittest

ROOT = Path(__file__).resolve().parents[2]
SOURCE = ROOT / "infra/modules/healthmodel.bicep"


class HealthModelTests(unittest.TestCase):
    source = SOURCE.read_text()

    def entity_block(self, name):
        match = re.search(rf"name: '{re.escape(name)}'\n(.*?)\n  \}}\n", self.source, re.S)
        self.assertIsNotNone(match, f"entity {name} not found")
        return match.group(1)

    def test_frontends_have_metric_and_browser_signals(self):
        for entity, role in (
            ("storefront-swa", "app-eshop"),
            ("admin-app", "app-admin"),
            ("manufacturing-app", "app-manufacturing"),
        ):
            block = self.entity_block(entity)
            self.assertNotIn("resourceHealthOnly", block, entity)
            self.assertIn(f"browserFailureSignal('{role}')", block, entity)

    def test_signals_use_observed_telemetry_role_names(self):
        # Functions HTTP requests are recorded under the site name, and the Container Apps
        # resource prefixes api-mcp with its environment ('[av-env-<token>]/api-mcp').
        self.assertIn("var functionsHostRole = 'av-func-${resourceToken}'", self.source)
        self.assertNotRegex(self.source, r'AppRoleName == \\?"api-(functions|mcp)\\?"')
        self.assertIn('AppRoleName == "${functionsHostRole}"', self.entity_block("functions"))
        self.assertIn('AppRoleName endswith "api-mcp"', self.entity_block("api-mcp"))

    def test_log_signals_use_cheapest_refresh_tier(self):
        refreshes = re.findall(
            r"signalKind: 'LogAnalyticsQuery'.*?refreshInterval: ([^\n]+)", self.source, re.S
        )
        self.assertGreaterEqual(len(refreshes), 7)
        self.assertTrue(all(r in ("logRefresh", "'PT15M'") for r in refreshes), refreshes)
        self.assertIn("var logRefresh = 'PT15M'", self.source)

    @unittest.skipUnless(shutil.which("az"), "Azure CLI with Bicep is required")
    def test_template_connects_application_to_builtin_root_with_health_objective(self):
        result = subprocess.run(
            ["az", "bicep", "build", "--file", str(SOURCE), "--stdout"],
            capture_output=True, text=True, timeout=180,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        template = json.loads(result.stdout)
        resources = template["resources"]
        root = resources["rootEntity"]
        model_name = resources["healthModel"]["name"]
        model_expression = model_name[1:-1]
        self.assertEqual(
            root["name"],
            f"[format('{{0}}/{{1}}', {model_expression}, {model_expression})]",
        )
        self.assertEqual(root["properties"]["healthObjective"], 99)
        self.assertEqual(
            root["properties"]["signalGroups"]["dependencies"],
            "[variables('worstOf')]",
        )
        self.assertEqual(template["variables"]["worstOf"], {"aggregationType": "WorstOf"})
        application = resources["applicationEntity"]
        link = resources["rootToApplication"]["properties"]
        self.assertEqual(link["parentEntityName"], model_name)
        self.assertEqual(link["childEntityName"], "adventureworks")
        self.assertEqual(
            application["name"],
            f"[format('{{0}}/{{1}}', {model_expression}, 'adventureworks')]",
        )
        self.assertIn(
            "map(journeyEntities, j => { parent: 'adventureworks', child: j.name })",
            self.source,
        )
        journeys = resources["journeys"]
        self.assertIn("unhealthy", journeys["properties"]["alerts"])


if __name__ == "__main__":
    unittest.main()
