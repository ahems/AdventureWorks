import importlib.util
import json
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location(
    "hosted_trust", ROOT / "scripts/utilities/hosted-agent-mcp-trust.py")
trust = importlib.util.module_from_spec(spec)
spec.loader.exec_module(trust)

SHARED = "3a3f63e6-0000-0000-0000-000000000001"
HOSTED = "3a3f63e6-0000-0000-0000-000000000002"
BLUEPRINT = "3a3f63e6-0000-0000-0000-000000000003"
OTHER = "3a3f63e6-0000-0000-0000-000000000004"
TENANT = "3a3f63e6-0000-0000-0000-000000000005"
SUBSCRIPTION = "3a3f63e6-0000-0000-0000-000000000006"
ENDPOINT = ("https://account.services.ai.azure.com/api/projects/project/agents/"
            "manufacturing-agent/endpoint/protocols/openai/responses?api-version=v1")


FINANCE = "3a3f63e6-0000-0000-0000-000000000007"
FINANCE_ENDPOINT = ENDPOINT.replace("/manufacturing-agent/", "/finance-agent/")
PEOPLE = "3a3f63e6-0000-0000-0000-000000000008"
PEOPLE_ENDPOINT = ENDPOINT.replace("/manufacturing-agent/", "/people-agent/")


def agent(principal=HOSTED, kind="hosted", name="manufacturing-agent"):
    return {"name": name, "versions": {"latest": {
        "definition": {"kind": kind},
        "instance_identity": {"principal_id": principal, "client_id": OTHER},
        "blueprint": {"principal_id": BLUEPRINT},
    }}}


def settings(principals=SHARED, previous_hosted=None, setting="MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID"):
    values = [{"name": trust.SETTING, "value": principals},
              {"name": "MCP_ENTRA_TENANT_ID", "value": TENANT}]
    if previous_hosted is not None:
        values.append({"name": setting, "value": previous_hosted})
    return values


class HostedAgentMcpTrustTests(unittest.TestCase):
    def resolve(self, deployed=None, configured=None, runtime=SHARED, endpoint=ENDPOINT,
                project_endpoint="", **options):
        responses = [{"principalId": runtime}]
        if endpoint or project_endpoint:
            responses.append(agent() if deployed is None else deployed)
        responses.append(settings() if configured is None else configured)
        with patch.object(trust, "azure_json",
                          side_effect=responses) as reads:
            result = trust.resolve_trust(endpoint, "resource-group", "mcp-app",
                                         "runtime-identity", SUBSCRIPTION, project_endpoint, **options)
        return result, reads.call_args_list

    def test_discovers_instance_principal_preserves_shared_and_uses_read_only_calls(self):
        result, calls = self.resolve()
        self.assertEqual(result, {"trusted": f"{SHARED},{HOSTED}", "functions": SHARED,
                                  "hosted": HOSTED, "endpoint": ENDPOINT})
        self.assertNotIn(BLUEPRINT, result["trusted"])
        self.assertNotIn(OTHER, result["trusted"])
        self.assertEqual(calls[0].args[0], [
            "identity", "show", "--resource-group", "resource-group", "--name", "runtime-identity",
            "--subscription", SUBSCRIPTION])
        self.assertEqual(calls[1].args[0], [
            "rest", "--method", "get", "--resource", "https://ai.azure.com", "--url",
            "https://account.services.ai.azure.com/api/projects/project/agents/"
            "manufacturing-agent?api-version=2025-11-15-preview", "--subscription", SUBSCRIPTION])
        self.assertEqual(calls[2].args[0][:6],
                         ["containerapp", "show", "--resource-group", "resource-group", "--name", "mcp-app"])

    def test_reruns_are_idempotent_and_preserve_other_explicit_trust(self):
        for configured in (f"{SHARED},{HOSTED},{OTHER}",
                           f"{SHARED}; {HOSTED.upper()} {OTHER},{SHARED}"):
            result, _ = self.resolve(configured=settings(configured))
            self.assertEqual(result["trusted"], f"{SHARED},{HOSTED},{OTHER}")

    def test_identity_rotation_adds_new_principal_without_revoking_existing_trust(self):
        result, _ = self.resolve(deployed=agent(OTHER), configured=settings(f"{SHARED},{HOSTED}"))
        self.assertEqual(result, {"trusted": f"{SHARED},{HOSTED},{OTHER}", "functions": SHARED,
                                  "hosted": OTHER, "endpoint": ENDPOINT})

    def test_identity_rotation_removes_only_the_previously_configured_hosted_principal(self):
        result, _ = self.resolve(deployed=agent(OTHER),
                                 configured=settings(f"{SHARED},{HOSTED},{BLUEPRINT}", HOSTED))
        self.assertEqual(result, {
            "trusted": f"{SHARED},{BLUEPRINT},{OTHER}", "functions": SHARED, "hosted": OTHER,
            "endpoint": ENDPOINT,
        })

    def test_missing_azd_endpoint_discovers_live_agent_from_selected_project(self):
        result, calls = self.resolve(endpoint="",
                                     project_endpoint="https://account.services.ai.azure.com/api/projects/project",
                                     configured=settings(f"{SHARED},{HOSTED}", HOSTED))
        self.assertEqual(result, {"trusted": f"{SHARED},{HOSTED}", "functions": SHARED,
                                  "hosted": HOSTED, "endpoint": ENDPOINT})
        self.assertEqual(len(calls), 3)
        self.assertIn(trust.agent_url(ENDPOINT), calls[1].args[0])

    def test_missing_or_invalid_project_never_clears_existing_hosted_trust(self):
        for project in ("", "https://attacker.test/api/projects/project",
                        "https://account.services.ai.azure.com/api/projects/project?other=1",
                        "https://account.services.ai.azure.com/api/projects/project/agents/other"):
            with self.subTest(project=project), patch.object(trust, "azure_json") as read:
                with self.assertRaises(ValueError):
                    trust.resolve_trust("", "group", "app", "identity", SUBSCRIPTION, project)
                read.assert_not_called()

    def test_runtime_identity_must_be_trusted_and_distinct_from_hosted(self):
        for runtime, configured, deployed in [
                (OTHER, settings(), agent()),
                (HOSTED, settings(f"{SHARED},{HOSTED}"), agent()),
                ("not-a-uuid", settings(), agent())]:
            with self.subTest(runtime=runtime), self.assertRaises(ValueError):
                self.resolve(runtime=runtime, configured=configured, deployed=deployed)

    def test_missing_or_invalid_identity_never_falls_back_to_blueprint_or_client(self):
        invalid = [agent(None), agent("not-a-uuid"), agent("0" * 32),
                   agent("00000000-0000-0000-0000-000000000000"), agent(kind="prompt"),
                   {}, {"name": "manufacturing-agent", "versions": {}}]
        missing = agent()
        del missing["versions"]["latest"]["instance_identity"]
        invalid.append(missing)
        for value in invalid:
            with self.subTest(value=value), self.assertRaises(ValueError):
                self.resolve(deployed=value)

    def test_missing_or_invalid_service_grant_configuration_fails_closed(self):
        for configured in ([], settings(""), settings("not-a-uuid"), settings(None),
                           [{"name": trust.SETTING, "value": SHARED}],
                           [{"name": trust.SETTING, "secretRef": "trust"},
                            {"name": "MCP_ENTRA_TENANT_ID", "value": TENANT}],
                           [None], {}):
            with self.subTest(configured=configured), self.assertRaises(ValueError):
                self.resolve(configured=configured)

    def test_rejects_foreign_or_unexpected_endpoint_before_any_azure_read(self):
        for endpoint in (ENDPOINT.replace("https:", "http:"),
                         ENDPOINT.replace("account.services.ai.azure.com", "attacker.test"),
                         ENDPOINT.replace("/manufacturing-agent/", "/other-agent/"),
                         ENDPOINT.replace("/manufacturing-agent/", "/manufacturing-agent/versions/1/"),
                         ENDPOINT.replace("https://", "https://user:password@"),
                         ENDPOINT + "#fragment"):
            with self.subTest(endpoint=endpoint), patch.object(trust, "azure_json") as read:
                with self.assertRaises(ValueError):
                    trust.resolve_trust(endpoint, "group", "app", "identity", SUBSCRIPTION)
                read.assert_not_called()

    def test_finance_agent_uses_its_own_endpoint_name_and_profile_setting(self):
        result, calls = self.resolve(deployed=agent(FINANCE, name="finance-agent"), endpoint=FINANCE_ENDPOINT,
                                     configured=settings(f"{SHARED},{HOSTED}"), agent_name="finance-agent")
        self.assertEqual(result, {"trusted": f"{SHARED},{HOSTED},{FINANCE}", "functions": SHARED,
                                  "hosted": FINANCE, "endpoint": FINANCE_ENDPOINT})
        self.assertIn("https://account.services.ai.azure.com/api/projects/project/agents/"
                      "finance-agent?api-version=2025-11-15-preview", calls[1].args[0])
        self.assertIn("MCP_HOSTED_FINANCE_PRINCIPAL_ID", calls[2].args[0][-1])
        self.assertNotIn("MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID", calls[2].args[0][-1])

    def test_finance_agent_chains_manufacturing_trust_and_rotates_only_its_own_principal(self):
        # The hook passes the Manufacturing result as the base list before api-mcp is updated.
        result, _ = self.resolve(deployed=agent(FINANCE, name="finance-agent"), endpoint=FINANCE_ENDPOINT,
                                 configured=settings(SHARED, OTHER, "MCP_HOSTED_FINANCE_PRINCIPAL_ID"),
                                 agent_name="finance-agent", trusted_override=f"{SHARED},{HOSTED},{OTHER}",
                                 distinct_from=[HOSTED])
        self.assertEqual(result["trusted"], f"{SHARED},{HOSTED},{FINANCE}")
        # A stale Finance setting that equals another agent's principal is never revoked.
        result, _ = self.resolve(deployed=agent(FINANCE, name="finance-agent"), endpoint=FINANCE_ENDPOINT,
                                 configured=settings(SHARED, HOSTED, "MCP_HOSTED_FINANCE_PRINCIPAL_ID"),
                                 agent_name="finance-agent", trusted_override=f"{SHARED},{HOSTED}",
                                 distinct_from=[HOSTED])
        self.assertEqual(result["trusted"], f"{SHARED},{HOSTED},{FINANCE}")

    def test_finance_agent_must_not_share_a_principal_or_accept_another_agent(self):
        with self.assertRaises(ValueError):
            self.resolve(deployed=agent(HOSTED, name="finance-agent"), endpoint=FINANCE_ENDPOINT,
                         agent_name="finance-agent", distinct_from=[HOSTED])
        with self.assertRaises(ValueError):
            self.resolve(deployed=agent(FINANCE), endpoint=FINANCE_ENDPOINT, agent_name="finance-agent")
        for endpoint, name in ((ENDPOINT, "finance-agent"), (FINANCE_ENDPOINT, "manufacturing-agent"),
                               (FINANCE_ENDPOINT, "other-agent")):
            with self.subTest(endpoint=endpoint, name=name), patch.object(trust, "azure_json") as read:
                with self.assertRaises(ValueError):
                    trust.resolve_trust(endpoint, "group", "app", "identity", SUBSCRIPTION, agent_name=name)
                read.assert_not_called()

    def test_people_agent_chains_after_finance_with_its_own_profile_and_distinct_principal(self):
        result, calls = self.resolve(deployed=agent(PEOPLE, name="people-agent"), endpoint=PEOPLE_ENDPOINT,
                                     configured=settings(f"{SHARED},{HOSTED},{FINANCE}"), agent_name="people-agent",
                                     trusted_override=f"{SHARED},{HOSTED},{FINANCE}",
                                     distinct_from=[HOSTED, FINANCE])
        self.assertEqual(result["trusted"], f"{SHARED},{HOSTED},{FINANCE},{PEOPLE}")
        self.assertEqual(result["hosted"], PEOPLE)
        self.assertIn("MCP_HOSTED_PEOPLE_PRINCIPAL_ID", calls[2].args[0][-1])
        for shared in (HOSTED, FINANCE):
            with self.subTest(shared=shared), self.assertRaises(ValueError):
                self.resolve(deployed=agent(shared, name="people-agent"), endpoint=PEOPLE_ENDPOINT,
                             agent_name="people-agent", distinct_from=[HOSTED, FINANCE])

    def test_root_hook_chains_people_trust_after_finance(self):
        hook = (ROOT / "scripts/hooks/postdeploy.sh").read_text()
        self.assertIn('redirect_env_pairs+=("MCP_HOSTED_PEOPLE_PRINCIPAL_ID=$people_principal")', hook)
        published = hook.index('get_azd_value "AGENT_PEOPLE_AGENT_RESPONSES_ENDPOINT"')
        fallback = hook.index('people_endpoint=$(get_azd_value "PEOPLE_AGENT_ENDPOINT")')
        finance = hook.index('--agent-name "finance-agent"')
        people = hook.index('--agent-name "people-agent"')
        self.assertLess(published, fallback)
        self.assertLess(finance, people)
        people_call = hook[people:hook.index("people_principal=", people)]
        self.assertIn('--trusted "$hosted_trust"', people_call)
        self.assertIn('--distinct-from "$hosted_principal"', people_call)
        self.assertIn('--distinct-from "$finance_principal"', people_call)
        self.assertLess(people, hook.index('redirect_env_pairs+=("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS='))
        self.assertIn('azd env set "PEOPLE_AGENT_ENDPOINT" "$people_endpoint"', hook)
        functions_hook = (ROOT / "scripts/hooks/api-functions-postdeploy.sh").read_text()
        self.assertIn('${people_agent_endpoint:+"PEOPLE_AGENT_ENDPOINT=$people_agent_endpoint"}', functions_hook)

    def test_missing_finance_endpoint_discovers_live_agent_from_selected_project(self):
        result, calls = self.resolve(deployed=agent(FINANCE, name="finance-agent"), endpoint="",
                                     project_endpoint="https://account.services.ai.azure.com/api/projects/project",
                                     agent_name="finance-agent")
        self.assertEqual(result["endpoint"], FINANCE_ENDPOINT)
        self.assertIn(trust.agent_url(FINANCE_ENDPOINT, "finance-agent"), calls[1].args[0])

    def test_cli_errors_do_not_leak_arbitrary_response_content(self):
        with patch.object(trust.subprocess, "run",
                          return_value=SimpleNamespace(returncode=1, stdout="secret", stderr="token")):
            with self.assertRaises(ValueError) as error:
                trust.azure_json(["rest"])
        self.assertNotIn("secret", str(error.exception))
        self.assertNotIn("token", str(error.exception))

    def test_cli_reads_use_json_and_capture_output_without_shell(self):
        with patch.object(trust.subprocess, "run", return_value=SimpleNamespace(
                returncode=0, stdout=json.dumps(agent()))) as run:
            self.assertEqual(trust.azure_json(["rest", "--method", "get"]), agent())
        self.assertEqual(run.call_args.args[0],
                         ["az", "rest", "--method", "get", "--only-show-errors", "--output", "json"])
        self.assertNotIn("shell", run.call_args.kwargs)

    def test_root_hook_wires_trust_before_functions_without_replacing_other_settings(self):
        hook = (ROOT / "scripts/hooks/postdeploy.sh").read_text()
        self.assertIn("principal_profiles=$(python3 scripts/utilities/hosted-agent-mcp-trust.py", hook)
        self.assertIn('redirect_env_pairs+=("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS=$hosted_trust")', hook)
        self.assertIn('redirect_env_pairs+=("MCP_FUNCTIONS_PRINCIPAL_ID=$functions_principal")', hook)
        self.assertIn('redirect_env_pairs+=("MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID=$hosted_principal")', hook)
        self.assertIn('--set-env-vars "${redirect_env_pairs[@]}"', hook)
        self.assertNotIn("--replace-env-vars", hook)
        # Service-scoped deploys must not silently drop the hosted principal from MCP trust.
        published = hook.index('get_azd_value "AGENT_MANUFACTURING_AGENT_RESPONSES_ENDPOINT"')
        fallback = hook.index('manufacturing_endpoint=$(get_azd_value "MANUFACTURING_AGENT_ENDPOINT")')
        self.assertLess(published, fallback)
        self.assertLess(fallback, hook.index("principal_profiles=$(python3"))
        self.assertLess(hook.index('redirect_env_pairs+=("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS='),
                        hook.index("bash scripts/hooks/api-functions-postdeploy.sh"))

    def test_root_hook_chains_finance_trust_and_publishes_its_endpoint(self):
        hook = (ROOT / "scripts/hooks/postdeploy.sh").read_text()
        self.assertIn('redirect_env_pairs+=("MCP_HOSTED_FINANCE_PRINCIPAL_ID=$finance_principal")', hook)
        published = hook.index('get_azd_value "AGENT_FINANCE_AGENT_RESPONSES_ENDPOINT"')
        fallback = hook.index('finance_endpoint=$(get_azd_value "FINANCE_AGENT_ENDPOINT")')
        manufacturing = hook.index('--agent-name "manufacturing-agent"')
        finance = hook.index('--agent-name "finance-agent"')
        self.assertLess(published, fallback)
        self.assertLess(fallback, manufacturing)
        self.assertLess(manufacturing, finance)
        finance_call = hook[finance:hook.index("finance_principal=", finance)]
        self.assertIn('--trusted "$hosted_trust"', finance_call)
        self.assertIn('--distinct-from "$hosted_principal"', finance_call)
        self.assertLess(finance, hook.index('redirect_env_pairs+=("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS='))
        self.assertIn('azd env set "FINANCE_AGENT_ENDPOINT" "$finance_endpoint"', hook)
        functions_hook = (ROOT / "scripts/hooks/api-functions-postdeploy.sh").read_text()
        self.assertIn('${finance_agent_endpoint:+"FINANCE_AGENT_ENDPOINT=$finance_agent_endpoint"}', functions_hook)
        postup = (ROOT / "scripts/hooks/postup.sh").read_text()
        self.assertIn("azd deploy finance-agent --no-prompt", postup)


if __name__ == "__main__":
    unittest.main()
