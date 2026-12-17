---
title: AI Finance Manager
summary: Hosted Foundry agent that investigates why company cash is falling, explains the root causes with evidence from the cash ledger and finance analytics, and, depending on its mode, records findings, proposes actions for approval or acts autonomously.
audience: [developer, demo-presenter]
components: [api-functions, finance-agent, api-mcp, app-admin]
related:
  - docs/features/finance/cash-ledger.md
  - docs/features/manufacturing/manufacturing-agent.md
  - docs/features/ai/decision-model.md
  - docs/features/ai/foundry-agents.md
  - docs/architecture/realtime-eventing.md
---

# AI Finance Manager

## What it does

When company cash falls below a floor, or the current burn rate leaves less runway than a
configured number of days, the AI Finance Manager runs a **financial review**. It reads the
[cash ledger](cash-ledger.md) and finance analytics through MCP tools, explains the root causes
of the cash movement with evidence, and then acts according to its **mode**:

| Mode | Name | Behaviour |
|---|---|---|
| 0 | Off (default) | No reviews run; the trigger is ignored and manual reviews are refused |
| 1 | ReadOnly | Investigates and records findings and root causes |
| 2 | ProposePending | Investigates and creates proposals for a finance user to approve or reject |
| 3 | FullyAutonomous | Investigates and executes finance actions itself |
| 4 | Guided | Like ProposePending, then a [Decision model](../ai/decision-model.md) triages each proposal |

The agent is the hosted `finance-agent` azd service (`host: azure.ai.agent`, Microsoft Agent
Framework). It mirrors the [manufacturing agent](../manufacturing/manufacturing-agent.md): the same
run history, visible steps, tool evidence, token costs and model-capacity backoff. It reaches
AdventureWorks data only through api-mcp MCP tools.

## Try it

**UI:** sign in to the Business Management Portal as **Wendy Kahn** (Finance Manager, `finance-admin`) or Ken
(`executive-admin`), open **Finance** and choose the **AI Finance Manager** tab. Pick a mode and an
auto-shutoff, set the cash floor, minimum runway and cooldown, then select **Run financial review**.
Steps, findings and proposals appear live. Signed in as Jean (`it-admin`), the Finance link is
greyed out.

**API:**

```bash
python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path /api/finance/agent-config

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path /api/finance/agent-config \
  --method PUT --data '{"mode": 4, "autoShutoffHours": 2, "cashFloorUsd": 0, "minRunwayDays": 7, "cooldownHours": 6}'

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path /api/finance/agent-runs --method POST --data '{}'

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path '/api/finance/agent-runs?limit=5'

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path '/api/finance/proposals?status=pending'
```

Running a review calls the chat model and the Decision model (Guided), so it has a small AI cost.

## How it works

```mermaid
sequenceDiagram
    participant SQL as "Azure SQL (Finance.Account)"
    participant T as "DatabaseChanges (CES)"
    participant Q as "finance-agent-queue"
    participant W as "Finance agent queue trigger"
    participant A as "Hosted finance-agent"
    participant M as "api-mcp finance tools"
    participant UI as "Business Management Portal (Finance)"
    SQL->>T: Finance.Account change
    T->>T: Mode not Off, cooldown elapsed, cash below floor or runway short
    T->>Q: Claim trigger (ETag) and enqueue review
    UI->>Q: Run financial review (manual)
    Q->>W: Dequeue run
    W->>A: Review request (trigger, cash, floor, mode, run id)
    A->>M: Read tools (and action tools in mode 3)
    A-->>W: Step callbacks and final JSON
    W->>W: Create proposals, Guided triage, record evidence and cost
    W-->>UI: finance-agent events
```

### Trigger

There is **no timer and no polling**. Every cash posting updates `Finance.Account`, which is one of
the tables streamed by Azure SQL Change Event Streaming. When a `DatabaseChanges` batch includes a
`Finance.Account` change, Functions reads the agent configuration and, unless the mode is Off or the
cooldown has not elapsed, makes one read of total USD cash and the net ledger change over the last
24 hours. It triggers a review when:

- **cash-floor**: cash is below `cashFloorUsd` (default `0`), or
- **runway**: the last 24 hours were cash-negative and `cash / daily burn` is below `minRunwayDays`
  (default `7`).

The trigger is claimed with ETag optimistic concurrency on the configuration row (`lastTriggeredAt`),
so concurrent batches enqueue at most one review per cooldown (default `6` hours). A finance user can
also start a review at any time with **Run financial review**; it is refused (409) when the mode is Off
or a review is already pending or running.

### Hosted agent and tools

The hosted agent receives a short request (trigger, cash, cash floor, mode, run id and an optional
step-callback URL) and requests api-mcp scopes for its mode: `finance.read` for ReadOnly and
ProposePending, plus `finance.write` for FullyAutonomous.

| Tool | Scope | Purpose |
|---|---|---|
| `get_finance_overview` | `finance.read` | Cash position, period inflows and outflows |
| `get_cash_flow` | `finance.read` | Cash in and out over time |
| `get_cash_breakdown` | `finance.read` | Net cash by category, vendor, product, department, store, territory and more |
| `get_working_capital` | `finance.read` | Receivables, payables and unshipped orders |
| `search_cash_ledger` | `finance.read` | Attributed ledger entries |
| `get_product_margins` | `finance.read` | Revenue, cost and gross profit per product |
| `get_promotion_performance` | `finance.read` | Discount given away per promotion |
| `get_ship_method_costs` | `finance.read` | Freight charged against ship-method cost |
| `get_store_profitability` | `finance.read` | Gross profit and unshipped value per B2B store |
| `get_payroll_summary` | `finance.read` | Payroll by department |
| `change_product_list_price` | `finance.write` | Change a product's list price |
| `discontinue_product` | `finance.write` | Stop selling a product |
| `adjust_promotion` | `finance.write` | Change or end a promotion's discount |
| `set_store_credit_hold` | `finance.write` | Put a B2B store on (or off) credit hold |

The action tools work only in FullyAutonomous mode: `FinanceAutonomyGuard` in api-mcp re-reads
`GET /api/finance/agent-config` before every hosted-agent action call. The hosted agent's service
principal profile (`HostedFinance`) does not include `record_cash_adjustment`; manual ledger
adjustments are human-only.

The final answer is structured JSON: a findings summary, root causes (title, detail, evidence,
estimated impact), tools used, actions executed (FullyAutonomous) and recommended actions
(ProposePending and Guided).

### Proposals

Functions turns each recommended action into a proposal after validating its kind and parameters.

| Kind | Executable? | On approval |
|---|---|---|
| `change_product_list_price`, `discontinue_product`, `adjust_promotion`, `set_store_credit_hold` | Yes | Executed in-process through `FinanceActionService`, as the approving user; outcome `executed` or `failed` |
| `advisory` (for example salaries, hiring, ship-method or supplier changes) | No | Marked `acknowledged`; nothing is changed |

Advisory items about people, such as overtime, can be tagged `handoff: hr-agent` for a
[governed HR review](../people/ai-hr-assistant.md#hand-offs). Finance can see shared workflow
status and decision counts without accessing People. **Approve all** executes executable proposals and acknowledges advisory
ones. Pending proposals expire after **24 hours** (the existing simulation maintenance timer marks them
`expired`).

In **Guided** mode, the Decision model reviews each new proposal and records a recommendation,
confidence and rationale that the UI shows next to it. A person still approves or rejects.

All finance actions, from people or the agent, use the same `FinanceActionService` path, require a
reason, and are recorded with the actor and, where applicable, the proposal id.

### Auto-shutoff

Like the manufacturing agent, a non-Off mode can be given an auto-shutoff (1–72 hours). After it
passes, the mode returns to Off.

### Routes

| Method | Route | Scope |
|---|---|---|
| GET / PUT | `/api/finance/agent-config` | `finance.read` / `finance.write` |
| GET / POST | `/api/finance/agent-runs` | `finance.read` / `finance.write` |
| POST | `/api/finance/agent-runs/{id}/step` | `finance.write` (hosted-agent progress callback) |
| GET | `/api/finance/agent-queue-status` | `finance.read` |
| DELETE | `/api/finance/agent-queue`, `/api/finance/agent-queue/poison` | `finance.write` |
| GET | `/api/finance/proposals` | `finance.read` |
| POST | `/api/finance/proposals/{id}/approve`, `/reject`, `/api/finance/proposals/approve-all`, `/reject-all` | `finance.write` |

All are internal-only. See [Functions routes](../../reference/functions-routes.md).

## Data & storage

| Store | Contents |
|---|---|
| `awFinanceAgentConfig` | Mode, auto-shutoff, cash floor, minimum runway, cooldown and `lastTriggeredAt` |
| `awFinanceAgentRuns` | Runs, steps, sanitized tool evidence, token usage and estimated cost |
| `awFinanceProposals` | Proposals with status, outcome, expiry and Guided triage |
| `finance-agent-queue` (+ poison) | Queued reviews |

All are provisioned by `infra/modules/storage.bicep`.

## Events

Group `finance-agent` (requires `finance.read`, internal users only): run, step, proposal, queue and
`config-changed` events. The Finance page invalidates its agent queries and the overview; there is no
polling. Payloads carry no business values.

## Security

- Functions routes: `finance.read` / `finance.write` (`finance-admin`, `executive-admin`); `it-admin`
  and other admin roles get 403.
- Hosted agent: service token from api-mcp with the `HostedFinance` profile
  (`MCP_HOSTED_FINANCE_PRINCIPAL_ID`); write tools gated by `FinanceAutonomyGuard`.
- Functions calls the agent with its managed identity.

## Configuration

| Setting | Where |
|---|---|
| `FINANCE_AGENT_ENDPOINT` | Functions; set by postdeploy from `AGENT_FINANCE_AGENT_RESPONSES_ENDPOINT` |
| `MCP_HOSTED_FINANCE_PRINCIPAL_ID` | api-mcp; the hosted finance agent's service principal |
| `AZURE_AI_MODEL_DEPLOYMENT_NAME` | Hosted agent model deployment (default `chat`) |

## Limits

- Mode 3 changes real demo data: list prices, product availability, promotions and store credit.
- The model may hit rate limits; reviews then pause and retry using the shared model-capacity backoff.
- Advisory recommendations are not executed by anything.

## Related code & docs

- `api-functions/Functions/DatabaseChangeNotifications.cs`, `api-functions/Services/FinanceActionService.cs`, `api-functions/Services/FinanceAgent*.cs`, `api-functions/Functions/FinanceAgent*.cs`
- `finance-agent/src/finance-agent/`
- `api-mcp/AdventureWorks/Tools/FinanceMcpTools.cs`, `api-mcp/AdventureWorks/Auth/FinanceAutonomyGuard.cs`
- [Cash ledger](cash-ledger.md) · [Finance agent service](../../services/finance-agent.md) · [Manufacturing agent](../manufacturing/manufacturing-agent.md)
