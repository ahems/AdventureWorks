#!/usr/bin/env python3
"""Resolve the deployed hosted identity and merge it into existing MCP trust.

Only performs Azure reads. The root postdeploy hook owns the Container App update.
"""

import argparse
import json
import re
import subprocess
import sys
from urllib.parse import urlsplit, urlunsplit
from uuid import UUID


SETTING = "MCP_TRUSTED_SERVICE_PRINCIPAL_IDS"
# Each hosted agent has its own instance principal and its own api-mcp profile setting.
HOSTED_AGENT_SETTINGS = {
    "manufacturing-agent": "MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID",
    "finance-agent": "MCP_HOSTED_FINANCE_PRINCIPAL_ID",
    "people-agent": "MCP_HOSTED_PEOPLE_PRINCIPAL_ID",
}
DEFAULT_AGENT = "manufacturing-agent"


def hosted_setting(agent_name):
    try:
        return HOSTED_AGENT_SETTINGS[agent_name]
    except KeyError as error:
        raise ValueError("Unsupported hosted agent name.") from error


def azure_json(arguments):
    result = subprocess.run(
        ["az", *arguments, "--only-show-errors", "--output", "json"],
        capture_output=True, text=True, check=False,
    )
    if result.returncode:
        # Do not echo arbitrary CLI output, deployment settings, or credentials.
        raise ValueError(f"Azure read failed ({arguments[0]}). Check deployment identity read permissions.")
    try:
        return json.loads(result.stdout)
    except ValueError as error:
        raise ValueError("Azure read returned invalid JSON.") from error


def principal_id(value):
    if not isinstance(value, str):
        raise ValueError("Hosted agent/MCP trust principal ID must be a UUID.")
    try:
        parsed = UUID(value)
    except ValueError as error:
        raise ValueError("Hosted agent/MCP trust principal ID must be a UUID.") from error
    if str(parsed) != value.lower() or parsed.int == 0:
        raise ValueError("Hosted agent/MCP trust principal ID must be a nonzero canonical UUID.")
    return str(parsed)


def agent_url(endpoint, agent_name=DEFAULT_AGENT):
    hosted_setting(agent_name)
    url = urlsplit(endpoint)
    if (url.scheme != "https" or not url.hostname or
            not url.hostname.endswith(".services.ai.azure.com") or
            url.username or url.password or url.port not in (None, 443) or url.fragment):
        raise ValueError("Expected an Azure Foundry HTTPS hosted-agent Responses endpoint.")
    match = re.fullmatch(
        r"(/api/projects/[A-Za-z0-9_-]+/agents/" + re.escape(agent_name) + r")/endpoint/protocols/openai/responses",
        url.path,
    )
    if not match:
        raise ValueError(f"Expected the {agent_name} deployment Responses endpoint.")
    return urlunsplit((url.scheme, url.netloc, match[1], "api-version=2025-11-15-preview", ""))


def resolve_trust(endpoint, resource_group, app_name, identity_name, subscription, project_endpoint="",
                  agent_name=DEFAULT_AGENT, trusted_override=None, distinct_from=()):
    """Merge one hosted agent's principal into MCP trust.

    trusted_override chains several agents in one hook run: it replaces the deployed
    allowlist with the previous agent's merged result. distinct_from lists principals of
    other hosted agents that this agent's principal must not share.
    """
    setting_name = hosted_setting(agent_name)
    subscription = str(UUID(subscription))
    if not endpoint:
        project = urlsplit(project_endpoint)
        if (not re.fullmatch(r"/api/projects/[A-Za-z0-9_-]+", project.path) or
                project.query or project.fragment):
            raise ValueError("A deployed hosted-agent endpoint or canonical Foundry project endpoint is required.")
        endpoint = project_endpoint + f"/agents/{agent_name}/endpoint/protocols/openai/responses?api-version=v1"
    url = agent_url(endpoint, agent_name)
    others = {principal_id(value) for value in distinct_from if value}
    identity = azure_json(["identity", "show", "--resource-group", resource_group,
                           "--name", identity_name, "--subscription", subscription])
    if not isinstance(identity, dict):
        raise ValueError("The selected runtime identity has an unexpected shape.")
    functions_principal = principal_id(identity.get("principalId"))

    hosted_principal = ""
    if url:
        agent = azure_json(["rest", "--method", "get", "--resource", "https://ai.azure.com",
                            "--url", url, "--subscription", subscription])
        if not isinstance(agent, dict) or agent.get("name") != agent_name:
            raise ValueError(f"Foundry did not return the expected {agent_name}.")
        versions = agent.get("versions")
        latest = versions.get("latest") if isinstance(versions, dict) else None
        if not isinstance(latest, dict):
            raise ValueError(f"The {agent_name} has no deployed latest version.")
        definition = latest.get("definition")
        if not isinstance(definition, dict) or definition.get("kind") != "hosted":
            raise ValueError(f"The {agent_name} is not a hosted agent; refusing to change MCP trust.")
        hosted_identity = latest.get("instance_identity")
        if not isinstance(hosted_identity, dict):
            raise ValueError("Hosted agent instance identity is not published; rerun deploy after identity creation.")
        # The assertion's oid is the instance principal, not the blueprint or client ID.
        hosted_principal = principal_id(hosted_identity.get("principal_id"))
        if hosted_principal == functions_principal:
            raise ValueError("Hosted agent and Functions must have distinct service principals.")
        if hosted_principal in others:
            raise ValueError("Each hosted agent must have a distinct service principal.")

    settings = azure_json([
        "containerapp", "show", "--resource-group", resource_group, "--name", app_name,
        "--subscription", subscription,
        "--query", "properties.template.containers[0].env[?name=='MCP_TRUSTED_SERVICE_PRINCIPAL_IDS' || "
                   f"name=='MCP_ENTRA_TENANT_ID' || name=='{setting_name}']",
    ])
    if not isinstance(settings, list) or any(not isinstance(item, dict) for item in settings):
        raise ValueError("MCP Container App settings have an unexpected shape.")
    values = {item.get("name"): item.get("value") for item in settings}
    principal_id(values.get("MCP_ENTRA_TENANT_ID"))
    existing = values.get(SETTING) if trusted_override is None else trusted_override
    if not isinstance(existing, str) or not existing.strip():
        raise ValueError("Existing shared-identity MCP trust is missing; refusing to replace it.")
    trusted = list(dict.fromkeys(principal_id(value) for value in re.split(r"[,;\s]+", existing.strip())))
    if functions_principal not in trusted:
        raise ValueError("Selected Functions identity is not in the existing MCP trust list.")
    previous_hosted = values.get(setting_name)
    if previous_hosted:
        previous_hosted = principal_id(previous_hosted)
        if previous_hosted == functions_principal:
            raise ValueError("Existing hosted and Functions profiles overlap.")
        # Never revoke a principal another hosted agent currently uses.
        if previous_hosted != hosted_principal and previous_hosted not in others:
            trusted = [value for value in trusted if value != previous_hosted]
    if hosted_principal and hosted_principal not in trusted:
        trusted.append(hosted_principal)
    return {"trusted": ",".join(trusted), "functions": functions_principal,
            "hosted": hosted_principal, "endpoint": endpoint}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--endpoint", default="")
    parser.add_argument("--project-endpoint", default="")
    parser.add_argument("--resource-group", required=True)
    parser.add_argument("--app-name", required=True)
    parser.add_argument("--identity-name", required=True)
    parser.add_argument("--subscription", required=True)
    parser.add_argument("--agent-name", default=DEFAULT_AGENT, choices=sorted(HOSTED_AGENT_SETTINGS))
    parser.add_argument("--trusted", default=None,
                        help="Merged allowlist from a previous agent in the same hook run.")
    parser.add_argument("--distinct-from", action="append", default=[],
                        help="Principal ID of another hosted agent that must not be reused.")
    args = parser.parse_args()
    try:
        print(json.dumps(resolve_trust(args.endpoint, args.resource_group, args.app_name,
                                       args.identity_name, args.subscription, args.project_endpoint,
                                       args.agent_name, args.trusted, args.distinct_from)))
    except (ValueError, OSError) as error:
        print(f"Hosted agent MCP trust resolution failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
