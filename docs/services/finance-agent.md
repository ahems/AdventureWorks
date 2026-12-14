---
title: Hosted AI Finance Manager (Foundry hosted agent)
summary: How the .NET AI Finance Manager runs as a Foundry hosted agent, how Functions invokes it when cash falls or on a manual review, how it authenticates to api-mcp with a managed-identity grant, which finance MCP tools each autonomy mode allows, its response contract, and how to deploy it.
audience: [developer, operator, architect, ai-agent]
components: [finance-agent, api-functions, api-mcp, infra]
related:
  - docs/services/manufacturing-agent.md
  - docs/services/api-mcp.md
  - docs/architecture/ai-architecture.md
  - docs/features/ai/foundry-agents.md
---

# Hosted AI Finance Manager

The AI Finance Manager investigates why AdventureWorks cash is falling or negative. It
separates **timing** effects (cash tied up in working capital) from **structural** losses,
quantifies each root cause in USD and then reports, proposes or acts, depending on the
configured autonomy mode. It is a .NET 10 app in
[`finance-agent/src/finance-agent/`](../../finance-agent/src/finance-agent/) that runs as a
**Foundry hosted agent** using the Responses protocol. It mirrors the
[hosted Manufacturing agent](manufacturing-agent.md) in structure, authentication and
deployment.

## How it is invoked

```mermaid
sequenceDiagram
    participant SQL as "Azure SQL"
    participant T as "DatabaseChanges (Finance.Account CES)"
    participant U as "Finance user"
    participant Q as "finance-agent-queue"
    participant F as "Functions finance agent queue trigger"
    participant A as "Hosted AI Finance Manager"
    participant M as "api-mcp"
    SQL->>T: "Finance.Account change"
    T->>T: "Read mode and thresholds; cash below floor or runway too short; claim cooldown"
    U->>F: "POST /api/finance/agent-runs (manual review)"
    T->>Q: "Enqueue run (cash-floor or runway)"
    Q->>F: "Dequeue"
    F->>A: "POST Responses request: trigger, cash, floor, mode, run ID"
    A->>M: "Managed-identity grant at /token"
    M-->>A: "MCP token with the mode's scopes"
    A->>M: "Finance MCP tool calls"
    A-->>F: "JSON: findingsSummary, rootCauses, toolsUsed, actionsExecuted, recommendedActions"
    F->>F: "Save run; in ProposePending or Guided create proposals (Guided: Decision triage); push finance-agent events"
```

- The mode, cash floor, minimum runway and cooldown live in the `awFinanceAgentConfig`
  table (mode defaults to Off). Runs are stored in `awFinanceAgentRuns` and proposals in
  `awFinanceProposals`. There is no timer and no polling: the `DatabaseChanges` Change
  Event Streaming handler evaluates the trigger when `Finance.Account` changes.
- Functions calls `FINANCE_AGENT_ENDPOINT` with an Entra token for `https://ai.azure.com`,
  with the same retry and shared model-capacity backoff behaviour as the Manufacturing
  agent (`ModelCapacity.cs` reports `rate_limit_exceeded retry_after=N`).
- **Guided** mode (4) sends the agent `Mode=ProposePending (2)`; a Decision model then
  triages each proposal.
- Progress is pushed to the `finance-agent` Web PubSub group.

### Message format

```text
Financial review requested.
Trigger=manual|cash-floor|runway
CashUsd=<decimal>
CashFloorUsd=<decimal>
Mode=ReadOnly (1) | Mode=ProposePending (2) | Mode=FullyAutonomous (3)
RunID=<guid>
StepCallbackUrl=<url>   (optional; the agent ignores it)
```

The agent requires exactly one recognised `Mode=` line and rejects the invocation otherwise.

### Response contract

The final message is only a JSON object:

```json
{
  "findingsSummary": "string",
  "rootCauses": [{"title": "Timing: …|Structural: …", "detail": "…", "evidence": "…", "impactUsd": 0}],
  "toolsUsed": ["get_finance_overview"],
  "actionsExecuted": [{"tool": "change_product_list_price", "target": "Product #776", "summary": "…"}],
  "recommendedActions": [{"kind": "change_product_list_price", "title": "…", "rationale": "…",
                          "parameters": {"productId": 776, "newListPrice": 1450.0},
                          "estimatedImpactUsd": 0, "handoff": null}]
}
```

- `recommendedActions` is populated only in ProposePending; `actionsExecuted` only in
  FullyAutonomous. A tool failure returns only `{"error":{"code":"tool_failure"}}`.
- Executable kinds: `change_product_list_price` `{productId, newListPrice}` (0.5x–2x of the
  current list price), `discontinue_product` `{productId}`, `adjust_promotion`
  `{specialOfferId, newDiscountPct | endNow}` and `set_store_credit_hold`
  `{storeId, creditHold}`. Everything else (salary, headcount, ship method, supplier terms)
  is kind `advisory`; HR items carry `"handoff": "hr-agent"`. Functions validates kinds and
  parameters before creating proposals; approving an executable proposal runs it through
  `FinanceActionService`, approving an advisory one acknowledges it.

## Investigation approach

The instructions in `Program.cs` direct the agent to:

1. Start with `get_finance_overview` and `get_cash_flow` to find when and why cash fell.
2. Drill into categories with `get_cash_breakdown` (procurement by vendor and product
   category, payroll by department, revenue by channel and territory).
3. Measure timing effects with `get_working_capital` (purchase orders paid ahead of receipt,
   inventory, unshipped customer orders).
4. Look for structural losses with `get_product_margins` (including list price below cost),
   `get_promotion_performance`, `get_ship_method_costs`, `get_store_profitability` and
   `get_payroll_summary`.
5. Never "fix" timing effects with price or catalogue changes; in FullyAutonomous mode take
   at most three high-confidence structural actions, always with a `reason`.

## Authentication to api-mcp

Identical to the Manufacturing agent: on each request the agent exchanges its
managed-identity token at api-mcp `/token` (grant
`urn:adventureworks:params:oauth:grant-type:managed-identity`, client
`adventureworks-agents`, resource `<api-mcp origin>/mcp`), requests exactly the current
mode's scopes and rejects a different granted set.

- After each deployment `postdeploy.sh` runs
  [`hosted-agent-mcp-trust.py`](../../scripts/utilities/hosted-agent-mcp-trust.py)
  `--agent-name finance-agent`, chained onto the Manufacturing result (`--trusted`,
  `--distinct-from`), and sets `MCP_HOSTED_FINANCE_PRINCIPAL_ID` plus the merged
  `MCP_TRUSTED_SERVICE_PRINCIPAL_IDS` on api-mcp in the same update. The Finance principal
  must differ from the Functions and Manufacturing principals.
- If both endpoint values are missing from azd state, the hook discovers and verifies the
  live `finance-agent` in `AI_FOUNDRY_PROJECT_ENDPOINT`; missing metadata fails the hook.
- api-mcp's `ServicePrincipalPolicy` `HostedFinance` profile limits the agent to its tools,
  and `FinanceAutonomyGuard` checks the current mode (`GET /api/finance/agent-config`)
  before any action tool runs.

## Tools by mode

| Mode | Scopes | Tools |
|---|---|---|
| ReadOnly, ProposePending, Guided | `mcp.access`, `finance.read` | 10 read tools: `get_finance_overview`, `get_cash_flow`, `get_cash_breakdown`, `get_working_capital`, `search_cash_ledger`, `get_product_margins`, `get_promotion_performance`, `get_ship_method_costs`, `get_store_profitability`, `get_payroll_summary` |
| FullyAutonomous | The above plus `finance.write` | The 10 read tools plus `change_product_list_price`, `discontinue_product`, `adjust_promotion` and `set_store_credit_hold` |

`record_cash_adjustment` is human-only and is never exposed to the agent.

## Runtime

| Setting | Value |
|---|---|
| Framework | Microsoft Agent Framework (`Microsoft.Agents.AI.Foundry.Hosting` 1.12.0-preview), Responses protocol, port 8088 |
| azd service | `finance-agent` in [`azure.yaml`](../../azure.yaml), `host: azure.ai.agent`, kind `hosted` |
| Size | 0.5 CPU, 1 Gi |
| Model | `AZURE_AI_MODEL_DEPLOYMENT_NAME`, set to `chatGptDeploymentName` (default `chat`) |
| Settings | `MCP_SERVICE_URL`, `APPLICATIONINSIGHTS_CONNECTION_STRING`, `OTEL_SERVICE_NAME=finance-agent`; Foundry injects `FOUNDRY_PROJECT_ENDPOINT` |
| Endpoint | azd stores `AGENT_FINANCE_AGENT_RESPONSES_ENDPOINT`; `postdeploy.sh` copies it to `FINANCE_AGENT_ENDPOINT` for Functions, and keeps the earlier value when a service-scoped deploy doesn't republish it |

## Deploying

```bash
azd deploy finance-agent --no-prompt
```

- `azd up` deploys the agent with the other services. If the endpoint is still missing
  afterwards, `postup.sh` runs the deploy command above.
- `postdeploy.sh` then refreshes the api-mcp trust settings and
  `api-functions-postdeploy.sh` writes `FINANCE_AGENT_ENDPOINT` to the Function App.
  [`recover-azd-env.py`](../../scripts/utilities/recover-azd-env.py) restores it from the
  Function App settings.
- [`finance-agent/azure.yaml`](../../finance-agent/azure.yaml) is a standalone project file
  for working on the agent on its own. The root `azure.yaml` is the one used for the demo.
- No new Azure RBAC is required: like the Manufacturing agent, the hosted agent identity
  only needs api-mcp trust, which the hook sets.

## Testing changes

Offline:

```bash
dotnet build finance-agent/src/finance-agent/finance-agent.csproj
python3 -B -m pytest tests/scripts/test_finance_agent_tools.py tests/scripts/test_hosted_agent_mcp_trust.py -q
```

Deploy with `azd deploy finance-agent --no-prompt` and test end-to-end in Azure. The
managed-identity grant only trusts the deployed agent's principal, so MCP tool calls from a
local run are rejected. FullyAutonomous runs change list prices, promotions and store
credit holds; run them intentionally.

See the project [README](../../finance-agent/README.md) for local run options.
