import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[2]
HELPER = ROOT / "scripts/hooks/seed-job-execution.sh"
WORKFLOW = ROOT / ".github/workflows/azd-up-service-principal.yml"


class SeedJobExecutionTests(unittest.TestCase):
    def run_helper(self, execution_name):
        with tempfile.TemporaryDirectory() as directory:
            output_file = Path(directory) / "github-output"
            environment = {
                **os.environ,
                "GITHUB_OUTPUT": str(output_file),
                "TEST_EXECUTION_NAME": execution_name,
            }
            script = f"""
set -e
az() {{
  case "$*" in
    *"job start"*) printf '%s\\n' "$TEST_EXECUTION_NAME" ;;
    *) echo "Unexpected az call: $*" >&2; return 90 ;;
  esac
}}
source "{HELPER}"
start_seed_job demo-seed-job demo-resource-group
"""
            result = subprocess.run(
                ["bash", "-c", script],
                env=environment,
                text=True,
                capture_output=True,
                timeout=10,
            )
            output = output_file.read_text() if output_file.exists() else ""
            return result, output

    def test_seed_start_publishes_exact_execution_to_github_actions(self):
        result, output = self.run_helper("demo-seed-job-abc123")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(output, "seed_execution_name=demo-seed-job-abc123\n")

    def test_invalid_execution_name_is_not_published(self):
        result, output = self.run_helper("valid-name\nmalicious=value")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("did not return an execution name", result.stderr)
        self.assertEqual(output, "")

    def run_postdeploy_steps(self, *, sql_network_access="Disabled"):
        workflow = yaml.load(WORKFLOW.read_text(), Loader=yaml.BaseLoader)
        steps = workflow["jobs"]["deploy"]["steps"]
        deployed = next(i for i, step in enumerate(steps) if step.get("id") == "azd_up")
        stubs = """
azd() {
    case "$*" in
        "env get-value SERVICE_SEED_JOB_NAME --no-prompt") echo demo-seed-job ;;
        "env get-value APP_URL --no-prompt") echo https://store.example/ ;;
        "env get-value APP_ADMIN_URL --no-prompt") echo https://admin.example ;;
        "env get-value APP_MANUFACTURING_URL --no-prompt") echo https://manufacturing.example ;;
        "env get-value SQL_SERVER_NAME --no-prompt") echo demo-sql ;;
        "env get-value MCP_SIGNING_KEY_VAULT_NAME --no-prompt") echo demo-vault ;;
        *) echo "Unexpected azd call: $*" >&2; return 1 ;;
    esac
}
az() {
    case "$*" in
        "sql server show --name demo-sql --resource-group rg-demo "*) echo "$SQL_NETWORK_ACCESS_FIXTURE" ;;
        "sql server firewall-rule list --server demo-sql --resource-group rg-demo "*) ;;
        "keyvault show --name demo-vault --resource-group rg-demo "*) ;;
        *) echo "Unexpected az call: $*" >&2; return 1 ;;
    esac
}
curl() {
    if [[ "${@: -1}" != https://api.ipify.org ]]; then
        echo "Unexpected HTTP request: $*" >&2
        return 1
    fi
    echo 192.0.2.1
}
sleep() {
    echo "Unexpected wait: $*" >&2
    return 1
}
export -f azd az curl sleep
"""
        with tempfile.TemporaryDirectory() as directory:
            summary = Path(directory) / "summary"
            result = subprocess.run(
                ["bash", "-e", "-c", stubs + "\n".join(step["run"] for step in steps[deployed + 1:])],
                env={
                    **os.environ,
                    "RESOURCE_GROUP": "demo",
                    "SEED_EXECUTION_NAME": "demo-seed-job-abc123",
                    "GITHUB_STEP_SUMMARY": str(summary),
                    "SQL_NETWORK_ACCESS_FIXTURE": sql_network_access,
                    "AW_GITHUB_AZ_STATE": "",
                },
                text=True,
                capture_output=True,
                timeout=10,
            )
            return result, summary.read_text() if summary.exists() else ""

    def test_github_finishes_without_seed_status_or_service_readiness(self):
        result, summary = self.run_postdeploy_steps()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("`demo-seed-job-abc123` (job: `demo-seed-job`) started; completion not checked", summary)
        self.assertIn("](https://store.example/health)", summary)

    def test_github_still_rejects_sql_network_cleanup_failure(self):
        result, summary = self.run_postdeploy_steps(sql_network_access="Enabled")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("expected Disabled", result.stderr)
        self.assertEqual(summary, "")


if __name__ == "__main__":
    unittest.main()
