---
title: Manufacturing agent
summary: Hosted Foundry agent that reacts to new sales orders, checks stock and capacity through MCP tools and, depending on its mode, reports findings, proposes actions for approval or acts autonomously.
audience: [developer, demo-presenter]
components: [api-functions, manufacturing-agent, api-mcp, app-manufacturing]
related:
  - docs/features/manufacturing/manufacturing-overview.md
  - docs/features/manufacturing/planning-and-feasibility.md
  - docs/features/ai/foundry-agents.md
  - docs/architecture/realtime-eventing.md
---

# Manufacturing agent

## What it does

When a sales order is placed, the manufacturing agent checks whether the ordered products can be supplied from stock, built from components or need purchasing. What it does next depends on the **agent mode**:

| Mode | Name | Behaviour |
|---|---|---|
| 0 | Off (default) | No runs are created |
| 1 | ReadOnly | Investigates and records findings |
| 2 | ProposePending | Investigates and creates proposals for a person to approve |
| 3 | FullyAutonomous | Investigates and starts manufacturing runs or places supply orders itself |
| 4 | Guided | Like ProposePending, then a [Decision model](../ai/decision-model.md) triages each proposal |

The agent is the hosted `manufacturing-agent` azd service (`host: azure.ai.agent`, Microsoft Agent Framework). It reaches AdventureWorks data only through the api-mcp MCP tools.

## Try it

**UI:** in the Manufacturing portal open **Manufacturing Agent** (`/manufacturing-agent`). Choose a mode and an auto-shutoff (1 h, 2 h, 4 h, 8 h, 1 day, 3 days or none). Mode 3 asks for confirmation. Place an order in the storefront or start the [shopping simulator](../simulators/shopping-simulator.md) and watch runs and steps appear.

**API:**

```bash
python3 scripts/utilities/azure-auth.py request --identity manufacturing \
  --resource functions --path /api/manufacturing/agent-config

python3 scripts/utilities/azure-auth.py request --identity manufacturing \
  --resource functions --path /api/manufacturing/agent-config \
  --method PUT --data '{"mode": 1, "autoShutoffHours": 1}'

python3 scripts/utilities/azure-auth.py request --identity manufacturing \
  --resource functions --path '/api/manufacturing/agent-runs?limit=5'

python3 scripts/utilities/azure-auth.py request --identity manufacturing \
  --resource functions --path '/api/manufacturing/agent-runs?history=true&limit=20&status=completed&from=2026-12-01T00:00:00Z&to=2026-12-03T00:00:00Z'
```

## How it works

```mermaid
sequenceDiagram
    participant SQL as "Azure SQL"
    participant T as "DatabaseChanges (order CES)"
    participant Q as "manufacturing-agent-queue"
    participant W as "ManufacturingAgentQueueTrigger"
    participant A as "Hosted manufacturing-agent"
    participant M as "api-mcp tools"
    participant UI as "Manufacturing portal"
    SQL->>T: "New SalesOrderHeader row"
    T->>T: "Read agent mode"
    alt "mode is not Off"
        T->>Q: "Enqueue run"
        T-->>UI: "run-created"
        Q->>W: "Dequeue"
        W->>W: "Re-check mode"
        W->>A: "POST responses (Mode=Name (n))"
        A->>M: "MCP tool calls (OAuth token)"
        M-->>A: "Stock, feasibility, vendors"
        A-->>W: "JSON findings"
        W-->>UI: "step-updated / run-completed"
    end
    opt "ProposePending or Guided"
        W->>W: "Create proposals"
        W->>W: "Guided only: Decision triage (execute, review or skip)"
        UI->>W: "Approve or reject"
    end
```

1. New `Sales.SalesOrderHeader` rows reach the `DatabaseChanges` Event Hubs trigger through Azure SQL Change Event Streaming (preview). Besides receipt and order-status work, `OrderPlacedProcessor` creates a run record and queues a message when the mode is not Off. The run ID is stored in the `awOrderPlacements` ledger before queueing, so a redelivered event never starts a second run. The trigger scales from zero, so the first order after an idle period waits for a cold start.
2. `ManufacturingAgentQueueTrigger` re-checks the mode (runs queued before the agent was switched off are discarded) and calls `MANUFACTURING_AGENT_ENDPOINT` with a token for `https://ai.azure.com`.
3. The agent must return JSON with `findingsSummary`, `toolsUsed`, `recommendedActions` and `actionsExecuted`. Invalid output and transient failures are retried with a 10 s × 2ⁿ back-off up to 8 times, then the message goes to the poison queue. Model rate limiting instead triggers a shared model-capacity pause that every queued run honours (see [Manufacturing agent service](../../services/manufacturing-agent.md)); those waits do not count toward the 8 retries. The host processes up to 16 messages at once (`maxDequeueCount` 5).
4. In ProposePending and Guided modes, recommended actions become proposals.
5. In Guided mode, `ManufacturingProposalGate` asks the Decision deployment to choose `execute`, `review` or `skip` for each new proposal (threshold 0.85):
   - **Confident skip:** the proposal is rejected automatically (`DecidedBy = decision`).
   - **Confident execute:** the proposal stays pending and shows **AI recommends approve · NN%**.
   - **Anything else** (low confidence, refusal, Decisions unavailable or not configured): the proposal stays pending as **AI suggests review**.

   The gate never executes an action. Approval stays with a signed-in planner, because executing needs a user token with `manufacturing.write`. Each triage emits a `ManufacturingProposal.Triaged` Application Insights event.

### Hosted agent and tools

The hosted agent exchanges its managed-identity assertion for an api-mcp token (client `adventureworks-agents`).

- **ReadOnly, ProposePending and Guided:** 18 read tools, such as stock, feasibility, shortage forecast and vendor lookups.
- **FullyAutonomous:** adds `manufacturing.write` and the `begin_manufacturing_run` and `place_supply_order` tools.

Functions sends Guided runs to the hosted agent as `Mode=ProposePending (2)`, so the agent and its tool set are unchanged. api-mcp's `ManufacturingAutonomyGuard` only allows write tools when the mode is 3 and the auto-shutoff has not passed. Postdeploy sets the service trust list (`MCP_TRUSTED_SERVICE_PRINCIPAL_IDS`, `MCP_HOSTED_MANUFACTURING_PRINCIPAL_ID`, `MCP_FUNCTIONS_PRINCIPAL_ID`).

### Component sourcing and escalations

When an order leaves a manufactured finished good below its safety stock or reorder
point, the agent calls `get_production_feasibility`. The tool lists shortfall
components under **Components to source**; the agent buys those components with
`get_supply_catalog` / `get_supply_quote`, never the finished good itself (finished
goods have no vendor offers). Orders must respect each vendor's stock and min/max
order quantity, split across vendors if needed. A vendor's max order quantity is per
purchase order, not a supply limit: a ProposePending/Guided recommendation covers the
full quantity (up to vendor stock) and approval splits it into several purchase orders
(for example 386 with a max of 100 becomes 100 + 100 + 100 + 86, at most 20 orders); in
FullyAutonomous the agent calls `place_supply_order` several times. When vendor stock is
short, everything available is bought and only the remainder is escalated. "Max Producible With Pending Supply
Orders" counts only supply orders already in flight, not purchases still to be made.

Some gaps cannot be closed with the tools, for example a component with no vendor,
or vendor stock below the shortfall (max order quantity alone is never a reason). The agent reports each one
in an optional `humanAttention` array (`productId`, `componentId`, `shortfall`,
`reason`, `suggestedAction`) in every mode. Functions sanitizes and stores up to 10
items in the run's `AttentionJson` column and sets `NeedsAttention`, so
`status=attention` filters history server-side. The `run-completed` event includes
`needsAttention`.

### Proposals

Proposals live in `awManufacturingProposals`. The queue trigger writes them in-process through `ManufacturingProposalService`; it has no user token for the OAuth-protected `POST proposals` route. A proposal expires after 5 minutes; the read-only list shows the newest 10 unexpired items, and `SimulationMaintenance_Timer` (every minute) rejects expired or overflow items. **Approve all** executes up to 20 pending proposals.

Each proposal records `DecidedBy` (`planner`, `decision` for Guided triage skips, or
`expired`) and an `ExecutionResult` (purchase or work order numbers, or the failure).
Run reads join each run's proposals by creation time and report an `outcome`:
`awaiting-approval`, `executed`, `approved`, `rejected`, `skipped` or `expired`. Older
rejections without `DecidedBy` count as expired when they happened at or after the TTL.

### Auto-shutoff

`autoShutoffHours` sets `autoShutoffAt`. When the time has passed, the next config read switches the mode back to Off.

### Routes

All are under `/api/manufacturing/`. Reads need `manufacturing.read`; changes need `manufacturing.write`.

| Route | Purpose |
|---|---|
| `GET`, `PUT agent-config` | Mode and auto-shutoff |
| `GET agent-runs?limit=5` | Recent runs (existing array response preserved) |
| `GET agent-runs?history=true` | Paginated `{items, nextCursor}` history; optional `limit` (1–100), `cursor` (or `before`), `search`, `status` (a run status or `attention`), `from` inclusive and `to` exclusive UTC timestamps |
| `GET agent-runs?history=true&summary=true` | `{runCount, pricedRunCount, estimatedUsd}` for `status` and `from`; sums list-price estimates from per-run usage columns without reading detail chunks |
| `POST agent-runs/{id}/step` | Step updates written by the run pipeline |
| `GET agent-queue-status` | Queue and poison-queue depth |
| `DELETE agent-queue`, `DELETE agent-queue/poison` | Clear the queues |
| `GET`, `POST proposals` | List or create proposals |
| `POST proposals/{id}/approve`, `proposals/{id}/reject` | Act on one proposal |
| `POST proposals/approve-all`, `proposals/reject-all` | Act on all pending proposals |

### Portal

`/manufacturing-agent` shows the run feed, step timeline, queue depth with a drain estimate and a warning above 20 pending runs. `AgentControlBanner` disables manual work-order creation while the agent is active. **Settings** can clear the queue and the poison queue.

The UI names the person who must act by role rather than "human": the signed-in
employee's job title (`HumanResources.Employee.JobTitle`, carried in the api-mcp
`job_title` claim; Peter Krebs is a Production Control Manager), falling back to
"Manufacturing Engineer". Runs with `humanAttention` items show an amber **Needs
{role} attention** badge and a supply-bottleneck box that links to the component's
supply page. A banner above the feed lists the last 24 hours of such runs, and the
history Status filter has a **Needs {role} attention** option. The API field and the
`status=attention` filter keep their names.

Every run carries an outcome badge and coloured edge: **Agent took action** (autonomous
actions or proposals, with executed/rejected counts), **Proposal expired — no {role}
response** (rose; the agent did its job but nobody approved in time) or **No action
taken** (nothing ordered or manufactured). The agent cannot create sales orders: its only
write tools are `begin_manufacturing_run` and `place_supply_order`, and the sales order is
the trigger for the run, so "no action" also means no sale was created. Each proposal is listed with its outcome and
execution result. The agent writes products and vendors as `Product #ID` / `Vendor #ID`;
run reads return a `names` map from the cached catalog (`CatalogNameService`) and the
feed shows names as underlined links to the product definition (`/define/products/{id}`)
or vendor page. Order and customer numbers stay as numbers; tool details
keep raw IDs.

A run that hit a hosted-agent problem shows a notice below its header: amber **Model
rate limited — expected in this demo** when the shared chat deployment ran out of token
quota and the run waited and retried; orange **Recovered … from a hosted-agent error**
with the error and run ID when it succeeded after another error; and a red alert with the
full error when it failed. The hosting adapter reports a model error that arrives inside
the response stream (for example a 429 mid tool loop) as a generic `server_error`, so the
agent converts top-level stream errors itself: rate limits become the content-free
`rate_limit_exceeded` signal (shared backoff) and other model errors become
`model_error code=X`. Functions explains the remaining `server_error` cases (model error
code, model stream ended without detail, or an unhandled agent exception) without
storing upstream text.

The recent feed shows **five activities**. **Activity History** remains accessible
while Off. Changing Status or Duration (Previous hour, the default; Previous day;
All) refreshes it immediately, and the header shows the summed estimated cost for
that range. Previous/Next pagination and expandable entries show full summaries,
one-row timing and usage/cost tables (price basis and evidence policy in info
tooltips), step timings and tool inputs/results. History is retained
for the environment's lifetime, not cleared by mode changes or queue cleanup.
Web PubSub invalidates both recent and history query keys; there is no polling or
manual refresh. New records do not shift an already-followed older-page cursor.

The API's optional `search` scans at most 250 matching storage rows per request.
An empty page may still have `nextCursor`; follow it to continue to older runs.

The Foundry hosting adapter drops MCP tool-call content from its response items,
so the agent's `ToolCallEvidence` middleware re-emits each MCP call and its
result (capped at 8,000 characters) as an informational `function_call` /
`function_call_output` pair. Functions pairs them by `call_id`. Runs recorded
before this change have no tool evidence. `check_inventory_availability` reports
available quantity, safety stock level, reorder point and a stock status, so the
agent can assess post-order safety levels. Tool evidence is projected into
explicit operational fields. Foundry's `response` wrapper retains redacted operational prose for
allowlisted non-customer manufacturing tools. Other plain-text MCP results, including
suspicious wrapped results, retain only recognized numeric operational labels.
Customer fields, credentials, raw wire payloads and hidden reasoning are
not stored. `get_order_details` results are withheld for privacy and shown as
"Customer data not logged"; its non-sensitive `orderId` input is kept. Missing tool results or model/usage metrics are shown as unavailable,
not invented; existing runs cannot retrospectively acquire evidence.

## Data & storage

| Store | Contents |
|---|---|
| `awManufacturingAgentRuns` | Runs, steps and sanitized activity evidence; oversized details use immutable chunk rows in this same table, below Azure Table's 64 KiB string / 1 MiB entity limits (no new infrastructure) |
| `awManufacturingProposals` | Pending, approved and rejected proposals |
| `awManufacturingAgentConfig` | Mode and `autoShutoffAt` |
| `manufacturing-agent-queue` (+ poison) | Queued runs |

## Events

Group `manufacturing-agent`: `run-created`, `run-started`, `step-updated`, `run-completed`, `config-changed`, `queue-cleared`, `poison-queue-cleared`, `state-changed`. The portal invalidates its run, proposal and queue queries; there is no polling.

## Security

- Functions routes: `manufacturing.read` / `manufacturing.write` (manufacturing-engineer role).
- Hosted agent: service token from api-mcp; write tools gated by `ManufacturingAutonomyGuard`.
- Functions calls the agent with its managed identity.

## Configuration

| Setting | Where |
|---|---|
| `MANUFACTURING_AGENT_ENDPOINT` | Functions; set by postdeploy from `AGENT_MANUFACTURING_AGENT_RESPONSES_ENDPOINT` |
| `AZURE_AI_MODEL_DEPLOYMENT_NAME` | Hosted agent model deployment (default `chat`) |
| Hosted agent resources | 0.5 CPU, 1 GiB (`manufacturing-agent/`) |

## Limits

- Each order creates one run; a busy shopping simulator can build a long queue. Use the drain estimate and clear the queue if needed.
- Mode 3 actions use real simulation resources (company cash in the [cash ledger](../finance/cash-ledger.md), inventory, vendor stock).

## Related code & docs

- `api-functions/Functions/DatabaseChangeNotifications.cs`, `api-functions/Services/OrderPlacementService.cs`, `ManufacturingAgentQueueTrigger.cs`, `ManufacturingAgentRunFunctions.cs`, `ManufacturingAgentConfigFunctions.cs`, `ManufacturingProposalFunctions.cs`
- `manufacturing-agent/mcp-tools/src/mcp-tools/Program.cs`
- `api-mcp/AdventureWorks/Auth/ManufacturingAutonomyGuard.cs`
- `tests/scripts/test_manufacturing_agent_tools.py`, `tests/scripts/test_hosted_agent_mcp_trust.py`
- [Foundry agents](../ai/foundry-agents.md) · [Real-time eventing](../../architecture/realtime-eventing.md)
