---
title: AI Finance Manager hosted agent (finance-agent/)
summary: Component README for the Microsoft Foundry hosted AI Finance Manager that investigates falling or negative cash with AdventureWorks finance MCP tools, covering its source files, settings, deployment, local runs and offline tests; runtime details live in docs/services/finance-agent.md.
audience: [developer, operator, ai-agent]
components: [finance-agent, api-mcp, api-functions]
related: [docs/services/finance-agent.md, docs/services/manufacturing-agent.md, docs/services/api-mcp.md, docs/features/authentication/END_TO_END_AUTHENTICATION.md]
---

# AI Finance Manager hosted agent (`finance-agent/`)

A **Microsoft Foundry hosted agent** (Microsoft Agent Framework, Responses protocol) that
investigates why AdventureWorks cash is falling or negative using the finance MCP tools.
It separates timing effects (working capital) from structural losses, quantifies root
causes in USD and — depending on the autonomy mode — reports, recommends or executes
corrective actions. The Functions finance agent queue trigger invokes its Responses
endpoint and records the run. Invocation, scopes per mode and runtime settings are
documented in **[docs/services/finance-agent.md](../docs/services/finance-agent.md)**.
The project mirrors the [Manufacturing agent](../manufacturing-agent/mcp-tools/README.md).

## Files

| Path | Purpose |
|---|---|
| `src/finance-agent/Program.cs` | Agent host and finance instructions |
| `src/finance-agent/McpServiceAuthentication.cs` | Per-mode tool allowlists/scopes and per-invocation managed-identity token exchange with api-mcp |
| `src/finance-agent/ToolCallEvidence.cs`, `ModelCapacity.cs` | MCP call evidence projection and sanitized model-capacity errors |
| `src/finance-agent/Telemetry/` | Privacy processors copied from api-mcp |
| `src/finance-agent/finance-agent.csproj`, `Dockerfile` | .NET 10 project and container definition (port 8088) |
| `azure.yaml` | Standalone azd project for working on the agent alone; the demo uses the root `azure.yaml` |
| `AGENTS.md`, `CLAUDE.md` | Coding-agent instructions |

## Telemetry

Identical to the Manufacturing agent: AgentHost owns OpenTelemetry export, the agent
pipeline is instrumented with sensitive-data capture disabled (source
`AdventureWorks.FinanceAgent`, service `finance-agent`), and unsafe span events are
withheld before export.

## How authentication works

Before **each invocation** the agent obtains a managed-identity assertion for
`api://AzureADTokenExchange/.default`, exchanges it at the api-mcp `/token` endpoint and
passes the bearer token to the hosted MCP tool. Tokens are never cached or logged.

| Mode | Scopes | Tools |
|---|---|---|
| ReadOnly (1), ProposePending (2) | `mcp.access finance.read` | `get_finance_overview`, `get_cash_flow`, `get_cash_breakdown`, `get_working_capital`, `search_cash_ledger`, `get_product_margins`, `get_promotion_performance`, `get_ship_method_costs`, `get_store_profitability`, `get_payroll_summary` |
| FullyAutonomous (3) | adds `finance.write` | adds `change_product_list_price`, `discontinue_product`, `adjust_promotion`, `set_store_credit_hold` |

`record_cash_adjustment` is human-only and never exposed to the agent. After deployment
the root `scripts/hooks/postdeploy.sh` resolves the agent's instance principal with
`scripts/utilities/hosted-agent-mcp-trust.py --agent-name finance-agent`, adds it to
api-mcp trust as `MCP_HOSTED_FINANCE_PRINCIPAL_ID` and publishes `FINANCE_AGENT_ENDPOINT`
for Functions.

## Settings

| Variable | Description |
|---|---|
| `FOUNDRY_PROJECT_ENDPOINT` | Injected by Foundry (and by `azd ai agent run` locally) |
| `AZURE_AI_MODEL_DEPLOYMENT_NAME` | Chat model deployment, declared in `azure.yaml` |
| `MCP_SERVICE_URL` | HTTPS api-mcp endpoint ending in `/mcp` |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Telemetry (injected when hosted) |

## Deploy

From the repository root:

```bash
azd deploy finance-agent --no-prompt
```

The root postdeploy hook must complete before any AI smoke test. Don't run
`azd provision`, `azd up` or `azd down` yourself (see the
[demo/POC policy](../.github/copilot-instructions.md#azure-environment-policy-demopoc-only)).

## Run locally

From this folder, `azd ai agent run` starts the agent on `http://localhost:8088` and
`azd ai agent invoke --local "<message>"` calls it (see `src/finance-agent/test-payload.txt`
for the message format). api-mcp trusts only the deployed agent's principal, so MCP tool
calls from a local run are rejected; test end-to-end against the deployed agent.

## Offline tests

No AI calls or Azure changes:

```bash
dotnet build finance-agent/src/finance-agent/finance-agent.csproj
python3 -B -m pytest tests/scripts/test_finance_agent_tools.py tests/scripts/test_hosted_agent_mcp_trust.py tests/scripts/test_remote_build_contexts.py -q
```

## Troubleshooting

Images built on ARM64 machines do not run on the hosted agent service. `azd deploy`
uses a remote build; for a local build use `docker build --platform=linux/amd64 -t image .`.
