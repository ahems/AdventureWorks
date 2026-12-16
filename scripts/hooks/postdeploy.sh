#!/bin/bash
# Root post-deploy hook. The hosted agents publish their
# endpoints into azd state only after their service deployments complete.

set -euo pipefail

environment_args=()
if [[ -n "${AZURE_ENV_NAME:-}" ]]; then
  environment_args=(--environment "$AZURE_ENV_NAME")
fi

get_azd_value() {
  local name=$1
  local raw first_line

  raw=$(azd env get-value "$name" "${environment_args[@]}" --no-prompt 2>&1 || true)
  if [[ "$raw" =~ [Ee][Rr][Rr][Oo][Rr].*not\ found ]] || \
     [[ "$raw" =~ [Nn]o\ value\ found ]] || \
     [[ -z "$raw" ]]; then
    echo ""
    return
  fi

  first_line=$(echo "$raw" | head -n1)
  first_line="${first_line%% WARNING*}"
  echo "$first_line" | xargs
}

manufacturing_endpoint=$(get_azd_value "AGENT_MANUFACTURING_AGENT_RESPONSES_ENDPOINT")

if [[ -z "$manufacturing_endpoint" ]]; then
  # A service-scoped `azd deploy` (or an env rebuilt by recover-azd-env.py) does not
  # republish the agent output. Reuse the last published endpoint so MCP trust keeps
  # the hosted principal; hosted-agent-mcp-trust.py re-verifies it live in Foundry.
  manufacturing_endpoint=$(get_azd_value "MANUFACTURING_AGENT_ENDPOINT")
  if [[ -n "$manufacturing_endpoint" ]]; then
    echo "Using the previously published hosted Manufacturing agent endpoint."
  else
    echo "Hosted Manufacturing agent endpoint missing from azd state; verifying it in the selected Foundry project."
  fi
else
  azd env set "MANUFACTURING_AGENT_ENDPOINT" "$manufacturing_endpoint" "${environment_args[@]}" --no-prompt >/dev/null
  echo "Published MANUFACTURING_AGENT_ENDPOINT from the hosted agent deployment."
fi

finance_endpoint=$(get_azd_value "AGENT_FINANCE_AGENT_RESPONSES_ENDPOINT")

if [[ -z "$finance_endpoint" ]]; then
  # Same fallback as the Manufacturing agent for service-scoped deploys and recovered envs.
  finance_endpoint=$(get_azd_value "FINANCE_AGENT_ENDPOINT")
  if [[ -n "$finance_endpoint" ]]; then
    echo "Using the previously published hosted Finance agent endpoint."
  else
    echo "Hosted Finance agent endpoint missing from azd state; verifying it in the selected Foundry project."
  fi
else
  azd env set "FINANCE_AGENT_ENDPOINT" "$finance_endpoint" "${environment_args[@]}" --no-prompt >/dev/null
  echo "Published FINANCE_AGENT_ENDPOINT from the hosted agent deployment."
fi

people_endpoint=$(get_azd_value "AGENT_PEOPLE_AGENT_RESPONSES_ENDPOINT")

if [[ -z "$people_endpoint" ]]; then
  # Same fallback as the Manufacturing agent for service-scoped deploys and recovered envs.
  people_endpoint=$(get_azd_value "PEOPLE_AGENT_ENDPOINT")
  if [[ -n "$people_endpoint" ]]; then
    echo "Using the previously published hosted People agent endpoint."
  else
    echo "Hosted People agent endpoint missing from azd state; verifying it in the selected Foundry project."
  fi
else
  azd env set "PEOPLE_AGENT_ENDPOINT" "$people_endpoint" "${environment_args[@]}" --no-prompt >/dev/null
  echo "Published PEOPLE_AGENT_ENDPOINT from the hosted agent deployment."
fi

# --- Wire MCP OAuth redirect URIs onto the api-mcp container app -------------
# api-mcp (the self-contained OAuth authorization server) is provisioned BEFORE
# the frontend apps, so it cannot reference their URLs at provision time without
# a circular dependency. We set the exact per-client redirect URIs here, after
# every app has a stable deployed URL. The OAuth server appends /oauth/callback
# to a bare origin, but we pass the full callback path for clarity. Existing
# api-mcp env vars are preserved (--set-env-vars only adds/updates the named
# variables). This is idempotent across re-runs of azd up.
mcp_app_name=$(get_azd_value "SERVICE_API_MCP_NAME")
resource_group=$(get_azd_value "AZURE_RESOURCE_GROUP")
subscription=$(get_azd_value "AZURE_SUBSCRIPTION_ID")
runtime_identity=$(get_azd_value "USER_MANAGED_IDENTITY_NAME")
eshop_url=$(get_azd_value "APP_URL")
admin_url=$(get_azd_value "APP_ADMIN_URL")
manufacturing_url=$(get_azd_value "APP_MANUFACTURING_URL")
inspector_url=$(get_azd_value "MCP_INSPECTOR_URL")

# Foundry assigns a hosted instance principal only when the agent is deployed.
# Resolve it from the deployed endpoint, not the project/blueprint/client identity.
# Merge with the current shared-identity allowlist; never replace existing trust.
if [[ -z "$mcp_app_name" || -z "$resource_group" || -z "$subscription" || -z "$runtime_identity" ]]; then
  echo "ERROR: api-mcp, resource group, subscription and runtime identity are required for MCP service trust." >&2
  exit 1
fi
project_endpoint=$(get_azd_value "AI_FOUNDRY_PROJECT_ENDPOINT")

# No MCP grants for either review host. Service-scoped deploys may only have
# the last published value. Never publish an endpoint from another project.
executive_endpoint=$(get_azd_value "AGENT_EXECUTIVE_AGENT_RESPONSES_ENDPOINT")
specialist_endpoint=$(get_azd_value "AGENT_REVIEW_SPECIALIST_A2A_ENDPOINT")
if [[ -z "$executive_endpoint" ]]; then
  executive_endpoint=$(get_azd_value "EXECUTIVE_AGENT_ENDPOINT")
fi
if [[ -z "$specialist_endpoint" ]]; then
  specialist_endpoint=$(get_azd_value "REVIEW_SPECIALIST_A2A_ENDPOINT")
fi
if [[ -z "$specialist_endpoint" && -n "$executive_endpoint" ]]; then
  # Some azd versions only publish Responses URLs. Confirm native discovery
  # before using the documented project-relative A2A endpoint.
  candidate="${project_endpoint%/}/agents/review-specialist/endpoint/protocols/a2a"
  if [[ "$project_endpoint" =~ ^https://[a-zA-Z0-9-]+\.services\.ai\.azure\.com/api/projects/[a-zA-Z0-9_-]+/?$ ]] &&
     az rest --method get --url "$candidate/agentCard/v1.0" --headers 'A2A-Version=1.0' \
       --resource https://ai.azure.com --only-show-errors --output json |
       jq -e '([.skills[].id] | sort) == ["finance","manufacturing","people"]' >/dev/null; then
    specialist_endpoint="$candidate"
  else
    echo "WARNING: The review specialist has not published its A2A skill card." >&2
  fi
fi
if [[ -n "$executive_endpoint" ]]; then
  if [[ "$executive_endpoint" != "${project_endpoint%/}/agents/executive-agent/endpoint/protocols/openai/responses?api-version=v1" ]]; then
    echo "ERROR: Unexpected Executive Advisor endpoint for this project." >&2
    exit 1
  fi
  azd env set "EXECUTIVE_AGENT_ENDPOINT" "$executive_endpoint" "${environment_args[@]}" --no-prompt >/dev/null
fi
if [[ -n "$specialist_endpoint" ]]; then
  # azd can append an API version. Discovery appends /agentCard/v1.0 to the
  # base URI, and the caller selects the A2A wire version with A2A-Version.
  specialist_endpoint=${specialist_endpoint%\?api-version=v1}
  if [[ "$specialist_endpoint" != "${project_endpoint%/}/agents/review-specialist/endpoint/protocols/a2a" ]]; then
    echo "ERROR: Unexpected review specialist endpoint for this project." >&2
    exit 1
  fi
  azd env set "REVIEW_SPECIALIST_A2A_ENDPOINT" "$specialist_endpoint" "${environment_args[@]}" --no-prompt >/dev/null
  if [[ "$(get_azd_value REVIEW_MANAGED_A2A_ENABLED)" == "true" ]]; then
    bash scripts/hooks/review-managed-a2a.sh "$project_endpoint" "$(get_azd_value PROJECT_RESOURCE_ID)" "$specialist_endpoint"
  fi
fi

principal_profiles=$(python3 scripts/utilities/hosted-agent-mcp-trust.py \
  --agent-name "manufacturing-agent" \
  --endpoint "$manufacturing_endpoint" \
  --project-endpoint "$project_endpoint" \
  --resource-group "$resource_group" \
  --app-name "$mcp_app_name" \
  --identity-name "$runtime_identity" \
  --subscription "$subscription")
hosted_trust=$(printf '%s' "$principal_profiles" | jq -er '.trusted')
functions_principal=$(printf '%s' "$principal_profiles" | jq -er '.functions')
hosted_principal=$(printf '%s' "$principal_profiles" | jq -r '.hosted')
manufacturing_endpoint=$(printf '%s' "$principal_profiles" | jq -er '.endpoint')
azd env set "MANUFACTURING_AGENT_ENDPOINT" "$manufacturing_endpoint" "${environment_args[@]}" --no-prompt >/dev/null

# Chain the Finance agent onto the Manufacturing result so one Container App update
# carries both hosted principals; each agent keeps its own api-mcp profile setting.
finance_profiles=$(python3 scripts/utilities/hosted-agent-mcp-trust.py \
  --agent-name "finance-agent" \
  --endpoint "$finance_endpoint" \
  --project-endpoint "$project_endpoint" \
  --resource-group "$resource_group" \
  --app-name "$mcp_app_name" \
  --identity-name "$runtime_identity" \
  --subscription "$subscription" \
  --trusted "$hosted_trust" \
  --distinct-from "$hosted_principal")
hosted_trust=$(printf '%s' "$finance_profiles" | jq -er '.trusted')
finance_principal=$(printf '%s' "$finance_profiles" | jq -r '.hosted')
finance_endpoint=$(printf '%s' "$finance_profiles" | jq -er '.endpoint')
azd env set "FINANCE_AGENT_ENDPOINT" "$finance_endpoint" "${environment_args[@]}" --no-prompt >/dev/null

# Chain the People agent onto the Finance result; it must not share either hosted principal.
people_profiles=$(python3 scripts/utilities/hosted-agent-mcp-trust.py \
  --agent-name "people-agent" \
  --endpoint "$people_endpoint" \
  --project-endpoint "$project_endpoint" \
  --resource-group "$resource_group" \
  --app-name "$mcp_app_name" \
  --identity-name "$runtime_identity" \
  --subscription "$subscription" \
  --trusted "$hosted_trust" \
  --distinct-from "$hosted_principal" \
  --distinct-from "$finance_principal")
hosted_trust=$(printf '%s' "$people_profiles" | jq -er '.trusted')
people_principal=$(printf '%s' "$people_profiles" | jq -r '.hosted')
people_endpoint=$(printf '%s' "$people_profiles" | jq -er '.endpoint')
azd env set "PEOPLE_AGENT_ENDPOINT" "$people_endpoint" "${environment_args[@]}" --no-prompt >/dev/null

if [[ -z "$mcp_app_name" || -z "$resource_group" ]]; then
  echo "Warning: api-mcp app name or resource group unavailable; skipping OAuth redirect URI wiring."
else
  redirect_env_pairs=()
  append_redirect() {
    local var_name=$1 base_url=$2
    [[ -z "$base_url" ]] && return
    base_url="${base_url%/}"
    case "$base_url" in
      */oauth/callback) : ;;
      *) base_url="${base_url}/oauth/callback" ;;
    esac
    redirect_env_pairs+=("${var_name}=${base_url}")
  }
  append_redirect "OAUTH_ESHOP_REDIRECT_URIS" "$eshop_url"
  append_redirect "OAUTH_ADMIN_REDIRECT_URIS" "$admin_url"
  append_redirect "OAUTH_MANUFACTURING_REDIRECT_URIS" "$manufacturing_url"
  append_redirect "OAUTH_INSPECTOR_REDIRECT_URIS" "$inspector_url"
  redirect_env_pairs+=("MCP_TRUSTED_SERVICE_PRINCIPAL_IDS=$hosted_trust")
  redirect_env_pairs+=("MCP_FUNCTIONS_PRINCIPAL_ID=$functions_principal")
  redirect_env_pairs+=("MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID=$hosted_principal")
  redirect_env_pairs+=("MCP_HOSTED_FINANCE_PRINCIPAL_ID=$finance_principal")
  redirect_env_pairs+=("MCP_HOSTED_PEOPLE_PRINCIPAL_ID=$people_principal")

  if [[ ${#redirect_env_pairs[@]} -gt 0 ]]; then
    echo "Configuring OAuth redirects and hosted agent MCP trust..."
    az containerapp update \
      --name "$mcp_app_name" \
      --resource-group "$resource_group" \
      --subscription "$subscription" \
      --set-env-vars "${redirect_env_pairs[@]}" \
      --output none
    echo "OAuth redirects and hosted agent MCP trust configured."
  else
    echo "Warning: no app URLs resolved; api-mcp OAuth clients will use development redirect URIs only."
  fi
fi

# Keep prompt-agent definitions synchronized during normal azd deploys without
# creating a second Foundry version during azd up's postprovision/postdeploy pair.
foundry_agent_config_hash=$(python3 scripts/utilities/agents/lib/agent-config-fingerprint.py \
  "$(get_azd_value "MODEL_ROUTER_DEPLOYMENT")")
deployed_foundry_agent_config_hash=$(get_azd_value "FOUNDRY_AGENT_CONFIG_HASH")
if [[ "$foundry_agent_config_hash" != "$deployed_foundry_agent_config_hash" ]]; then
  echo "Foundry agent provisioning sources changed; applying reviewed definitions."
  bash scripts/utilities/create-foundry-agents.sh
  azd env set "FOUNDRY_AGENT_CONFIG_HASH" "$foundry_agent_config_hash" "${environment_args[@]}" --no-prompt >/dev/null
fi

# The single place Functions agent settings are applied (no api-functions service hook):
# runs after every service has deployed, so the Functions app receives the newly
# published hosted-agent endpoint as well as the other agent settings. Prompt-agent
# definitions are re-applied above only when their fingerprint changes.
bash scripts/hooks/api-functions-postdeploy.sh