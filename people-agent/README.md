---
title: AI HR Assistant hosted agent (people-agent/)
summary: Component README for the Microsoft Foundry hosted AI HR Assistant that plans staffing within working-time rules, clears clean timecards and proposes HR actions with AdventureWorks People MCP tools, covering its source files, settings, deployment, local runs and offline tests.
audience: [developer, operator, ai-agent]
components: [people-agent, api-mcp, api-functions]
related: [finance-agent/README.md, docs/services/manufacturing-agent.md, docs/services/api-mcp.md, docs/features/authentication/END_TO_END_AUTHENTICATION.md]
---

# AI HR Assistant hosted agent (`people-agent/`)

A **Microsoft Foundry hosted agent** (Microsoft Agent Framework, Responses protocol) that
plans AdventureWorks staffing with the People MCP tools. It covers production staffing gaps
within working-time rules (8 h shifts, overtime above 40 h/week flagged, at least 10 h rest,
at most 6 consecutive days, qualified staff only, approved leave respected), clears
exception-free timecards and — depending on the autonomy mode — reports, proposes or
drafts and publishes roster cover. It never uses or infers protected attributes and pay
recommendations are always advisory. The Functions `PeopleAgentQueueTrigger` invokes its
Responses endpoint (`PEOPLE_AGENT_ENDPOINT`), validates the JSON output and records the run.
The project mirrors the [AI Finance Manager](../finance-agent/README.md).

## Files

| Path | Purpose |
|---|---|
| `src/people-agent/Program.cs` | Agent host and HR instructions (working-time rules, preference order, output contract) |
| `src/people-agent/McpServiceAuthentication.cs` | Per-mode tool allowlists/scopes and per-invocation managed-identity token exchange with api-mcp |
| `src/people-agent/ToolCallEvidence.cs`, `ModelCapacity.cs` | MCP call evidence projection and sanitized model-capacity errors |
| `src/people-agent/Telemetry/` | Privacy processors copied from api-mcp |
| `src/people-agent/people-agent.csproj`, `Dockerfile` | .NET 10 project and container definition (port 8088) |
| `azure.yaml` | Standalone azd project for working on the agent alone; the demo uses the root `azure.yaml` |
| `AGENTS.md`, `CLAUDE.md` | Coding-agent instructions |

## Telemetry

Identical to the Manufacturing and Finance agents: AgentHost owns OpenTelemetry export, the
agent pipeline is instrumented with sensitive-data capture disabled (source
`AdventureWorks.PeopleAgent`, service `people-agent`), and unsafe span events are withheld
before export.

## How authentication works

Before **each invocation** the agent obtains a managed-identity assertion for
`api://AzureADTokenExchange/.default`, exchanges it at the api-mcp `/token` endpoint and
passes the bearer token to the hosted MCP tool. Tokens are never cached or logged.

| Mode | Scopes | Tools |
|---|---|---|
| ReadOnly | `mcp.access people.read people.pay.read finance.read manufacturing.read` | `get_people_overview`, `search_employees`, `get_employee_profile`, `get_org_chart`, `get_timecard_exceptions`, `get_time_off_calendar`, `get_staffing_coverage`, `get_qualified_available_staff`, `get_recruiting_pipeline`, `get_compensation_summary`, `get_payroll_summary`, `get_finance_overview`, `get_manufacturing_workforce` |
| ProposePending | adds `people.write` | adds `draft_roster_assignments` |
| FullyAutonomous | adds `people.write` | adds `draft_roster_assignments`, `publish_roster_drafts`, `approve_clean_timecards` |

`people.pay.write` (pay changes, payroll approval) is human-only and never requested in any
mode. The invocation message carries one `Mode=ReadOnly|ProposePending|FullyAutonomous`
line (an optional ` (1)`/` (2)`/` (3)` suffix is accepted). After deployment the root
`scripts/hooks/postdeploy.sh` resolves the agent's instance principal with
`scripts/utilities/hosted-agent-mcp-trust.py --agent-name people-agent`, adds it to api-mcp
trust as `MCP_HOSTED_PEOPLE_PRINCIPAL_ID` and publishes `PEOPLE_AGENT_ENDPOINT` for Functions.

## Output

A single JSON object: `summary`, `findings[]`, `humanAttention[]` (`reason`, `detail`,
`suggestedAction`), `proposals[]` (`kind`, `title`, `rationale`, kind-specific IDs,
`estimatedCostImpactUsd`, `handoff`) and `handoffs[]` (`targetAgent`, `summary`). Proposals
with material cost set `handoff: "finance-agent"`. Functions rejects unknown kinds, IDs not
created by the run, writes outside the mode and any protected-attribute wording.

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
azd deploy people-agent --no-prompt
```

The root postdeploy hook must complete before any AI smoke test. Don't run
`azd provision`, `azd up` or `azd down` yourself (see the
[demo/POC policy](../.github/copilot-instructions.md#azure-environment-policy-demopoc-only)).

## Run locally

From this folder, `azd ai agent run` starts the agent on `http://localhost:8088` and
`azd ai agent invoke --local "<message>"` calls it (see `src/people-agent/test-payload.txt`
for the message format). api-mcp trusts only the deployed agent's principal, so MCP tool
calls from a local run are rejected; test end-to-end against the deployed agent.

## Offline tests

No AI calls or Azure changes:

```bash
dotnet build people-agent/src/people-agent/people-agent.csproj
python3 -B -m pytest tests/scripts/test_people_agent_tools.py tests/scripts/test_hosted_agent_mcp_trust.py tests/scripts/test_remote_build_contexts.py -q
```

## Troubleshooting

Images built on ARM64 machines do not run on the hosted agent service. `azd deploy`
uses a remote build; for a local build use `docker build --platform=linux/amd64 -t image .`.
