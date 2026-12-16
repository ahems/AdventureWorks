#!/bin/bash
# Optional managed-tool capability probe, provisioned at deploy time. Do not attach
# it to the Advisor: governed reviews must pass through Functions' dispatch gate.
set -euo pipefail
project=${1%/}
resource_id=$2
specialist=$3
if [[ ! "$project" =~ ^https://[a-zA-Z0-9-]+\.services\.ai\.azure\.com/api/projects/[a-zA-Z0-9_-]+$ ||
      ! "$resource_id" =~ ^/subscriptions/[a-fA-F0-9-]+/resourceGroups/[^/]+/providers/Microsoft.CognitiveServices/accounts/[^/]+/projects/[^/]+$ ||
      "$specialist" != "$project/agents/review-specialist/endpoint/protocols/a2a" ]]; then
  echo "ERROR: Expected a Foundry project, resource ID and its native specialist endpoint." >&2
  exit 1
fi

environment_args=()
if [[ -n "${AZURE_ENV_NAME:-}" ]]; then
  environment_args=(--environment "$AZURE_ENV_NAME")
fi
connection="$resource_id/connections/review-specialist-a2a"
properties=$(jq -cn --arg target "$specialist" '{properties:{
  category:"RemoteA2A", group:"ServicesAndApps", authType:"AgenticIdentityToken",
  audience:"https://ai.azure.com", target:$target, credentials:{}, metadata:{ApiType:"Azure"}
}}')
az rest --method put --url "https://management.azure.com$connection?api-version=2026-11-01" \
  --body "$properties" --output none --only-show-errors

toolbox="$project/toolboxes/review-specialist"
definition=$(jq -cn --arg connection "$connection" '{description:"Aggregate review specialist capability test",
  tools:[{type:"a2a", a2a_version:"1.0", project_connection_id:$connection}]}')
# A version creation is not idempotent. Reuse this deployment's unchanged version.
hash=$(printf '%s\n' "$toolbox" "$definition" | sha256sum | cut -d' ' -f1)
previous=$(azd env get-value REVIEW_A2A_TOOLBOX_HASH "${environment_args[@]}" --no-prompt 2>/dev/null || true)
if [[ "$hash" != "$previous" ]]; then
  version=$(az rest --method post --url "$toolbox/versions?api-version=v1" \
    --resource https://ai.azure.com --body "$definition" --only-show-errors --query version --output tsv)
  if [[ ! "$version" =~ ^[0-9]+$ ]]; then
    echo "ERROR: Foundry did not return a review toolbox version." >&2
    exit 1
  fi
  azd env set REVIEW_A2A_TOOLBOX_ENDPOINT "$toolbox/versions/$version/mcp?api-version=v1" "${environment_args[@]}" --no-prompt >/dev/null
  azd env set REVIEW_A2A_TOOLBOX_HASH "$hash" "${environment_args[@]}" --no-prompt >/dev/null
fi
echo "Configured the review A2A project connection and toolbox. Managed invocation not tested."
