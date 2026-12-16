#!/bin/bash
set -euo pipefail

#############################################
# Color output helpers
#############################################
# Only use colors if output is to a terminal
if [[ -t 1 ]]; then
  color_cyan() { printf '\033[36m%s\033[0m\n' "$1"; }
  color_green() { printf '\033[32m%s\033[0m\n' "$1"; }
  color_yellow() { printf '\033[33m%s\033[0m\n' "$1"; }
  color_bold() { printf '\033[1m%s\033[0m\n' "$1"; }
else
  color_cyan() { printf '%s\n' "$1"; }
  color_green() { printf '%s\n' "$1"; }
  color_yellow() { printf '%s\n' "$1"; }
  color_bold() { printf '%s\n' "$1"; }
fi

#############################################
# azd environment variable helpers
#############################################
get_azd_value() {
  local name=$1
  local default=${2:-}
  local raw first_line
  
  raw=$(azd env get-value "$name" 2>&1 || true)
  
  # Check for error patterns or empty result
  if [[ "$raw" =~ [Ee][Rr][Rr][Oo][Rr].*not\ found ]] || \
     [[ "$raw" =~ [Nn]o\ value\ found ]] || \
     [[ -z "$raw" ]]; then
    echo "$default"
    return
  fi
  
  # Take only the first line: older azd versions emit a multi-line upgrade warning
  # to stdout after the value (e.g. "WARNING: your version of azd is out of date").
  first_line=$(echo "$raw" | head -n1)
  first_line="${first_line%% WARNING*}"
  echo "$first_line" | xargs
}

#############################################
# Main
#############################################

echo ""
agent_endpoint=$(get_azd_value "AGENT_MANUFACTURING_AGENT_RESPONSES_ENDPOINT")
if [[ -z "$agent_endpoint" ]]; then
  color_cyan "Deploying the Manufacturing Hosted Agent..."
  AZURE_DEV_USER_AGENT=microsoft_foundry_skill azd deploy manufacturing-agent --no-prompt
  color_green "Manufacturing Hosted Agent deployed successfully."
fi

finance_agent_endpoint=$(get_azd_value "AGENT_FINANCE_AGENT_RESPONSES_ENDPOINT")
if [[ -z "$finance_agent_endpoint" ]]; then
  color_cyan "Deploying the Finance Hosted Agent..."
  AZURE_DEV_USER_AGENT=microsoft_foundry_skill azd deploy finance-agent --no-prompt
  color_green "Finance Hosted Agent deployed successfully."
fi

people_agent_endpoint=$(get_azd_value "AGENT_PEOPLE_AGENT_RESPONSES_ENDPOINT")
if [[ -z "$people_agent_endpoint" ]]; then
  color_cyan "Deploying the People Hosted Agent..."
  AZURE_DEV_USER_AGENT=microsoft_foundry_skill azd deploy people-agent --no-prompt
  color_green "People Hosted Agent deployed successfully."
fi

# Host-side SQL setup has completed. The seed job and runtime services use the
# private endpoint, so an ongoing seed does not require public SQL access.
sql_server=$(get_azd_value "SQL_SERVER_NAME")
resource_group=$(get_azd_value "AZURE_RESOURCE_GROUP")
if [[ -z "$sql_server" || -z "$resource_group" ]]; then
  echo "ERROR: SQL_SERVER_NAME or AZURE_RESOURCE_GROUP is missing; cannot disable public SQL access." >&2
  exit 1
fi

echo "Disabling public network access to Azure SQL..."
if ! az sql server update \
  --name "$sql_server" \
  --resource-group "$resource_group" \
  --enable-public-network false \
  --only-show-errors \
  --output none; then
  echo "ERROR: Could not disable public SQL access. Removing the temporary client firewall rule." >&2
  if ! az sql server firewall-rule delete \
    --server "$sql_server" \
    --resource-group "$resource_group" \
    --name "AllowClient" \
    --output none 2>/dev/null; then
    echo "WARNING: Could not remove AllowClient; public SQL networking remains enabled and requires manual cleanup." >&2
  fi
  exit 1
fi

az sql server firewall-rule delete \
  --server "$sql_server" \
  --resource-group "$resource_group" \
  --name "AllowClient" \
  --output none 2>/dev/null || \
  echo "WARNING: Public SQL access is disabled, but the AllowClient firewall rule could not be removed."
color_green "Azure SQL public network access disabled."

if [[ -z "$(get_azd_value EXECUTIVE_AGENT_ENDPOINT)" ]]; then
  color_cyan "Deploying the Executive Advisor..."
  AZURE_DEV_USER_AGENT=microsoft_foundry_skill azd deploy executive-agent --no-prompt
fi
if [[ -z "$(get_azd_value REVIEW_SPECIALIST_A2A_ENDPOINT)" ]]; then
  color_cyan "Deploying the business review specialist..."
  AZURE_DEV_USER_AGENT=microsoft_foundry_skill azd deploy review-specialist --no-prompt
fi
if [[ -z "$(get_azd_value EXECUTIVE_AGENT_ENDPOINT)" || -z "$(get_azd_value REVIEW_SPECIALIST_A2A_ENDPOINT)" ]]; then
  echo "ERROR: Missing Executive Advisor or native A2A review endpoint after deployment." >&2
  exit 1
fi

echo ""

# Get URLs from azd environment
static_web_url=$(get_azd_value "SERVICE_APP_URL")
api_url=$(get_azd_value "API_URL")
api_functions_url=$(get_azd_value "API_FUNCTIONS_URL")
admin_url=$(get_azd_value "APP_ADMIN_URL")
manufacturing_url=$(get_azd_value "APP_MANUFACTURING_URL")
mcp_inspector_url=$(get_azd_value "MCP_INSPECTOR_URL")

# Fallback: try to construct static web app URL from service name
if [[ -z "$static_web_url" ]]; then
  app_name=$(get_azd_value "SERVICE_APP_NAME")
  if [[ -n "$app_name" ]]; then
    resource_group=$(get_azd_value "AZURE_RESOURCE_GROUP")
    subscription_id=$(get_azd_value "AZURE_SUBSCRIPTION_ID")
    
    if [[ -n "$resource_group" ]] && [[ -n "$subscription_id" ]]; then
      static_web_url=$(az staticwebapp show \
        --name "$app_name" \
        --resource-group "$resource_group" \
        --subscription "$subscription_id" \
        --query "defaultHostname" -o tsv 2>/dev/null || true)
      
      if [[ -n "$static_web_url" ]]; then
        static_web_url="https://$static_web_url"
      fi
    fi
  fi
fi

echo ""
color_bold "AdventureWorks Azure demo is deployed."
echo ""

if [[ -n "$static_web_url" ]]; then
  color_cyan "Start here — storefront:"
  echo "  $static_web_url"
  echo ""
  color_cyan "Service and seed-data status:"
  echo "  $static_web_url/health"
  echo "  Seeding runs independently and may still be in progress. Check this page for completion or failure."
  echo ""
else
  echo "WARNING: The storefront URL was not found. Check the azd deployment output." >&2
fi

if [[ -n "$admin_url" ]]; then
  color_cyan "Admin portal (may take a moment to wake from scale-to-zero):"
  echo "  $admin_url"
  echo ""
fi

if [[ -n "$manufacturing_url" ]]; then
  color_cyan "Manufacturing dashboard (may take a moment to wake from scale-to-zero):"
  echo "  $manufacturing_url"
  echo ""
fi

if [[ -n "$api_url" ]]; then
  # Strip /graphql and any trailing slashes to get base URL
  api_base_url="${api_url%/graphql*}"
  api_base_url="${api_base_url%/}"
  color_cyan "API exploration:"
  echo "  GraphQL endpoint: $api_url"
  echo "  REST OpenAPI document: $api_base_url/api/openapi"
  if [[ -n "$api_functions_url" ]]; then
    echo "  Functions API browser: ${api_functions_url%/}/api/swagger/ui"
  fi
  echo ""
fi

if [[ -n "$mcp_inspector_url" ]]; then
  color_cyan "Optional — MCP Inspector:"
  echo "  $mcp_inspector_url"
  echo ""
fi

color_yellow "When the demo is finished, delete its Azure resources to stop ongoing costs:"
echo "  azd down --no-prompt"
echo "Run that command from this project directory. Deploy again later with 'azd up --no-prompt'."
echo ""
