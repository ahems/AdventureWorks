---
title: "AI architecture: Microsoft Foundry, agents, MCP tools and models"
summary: Model deployments, prompt and hosted agents, delegated MCP tokens, Foundry guardrails, SQL vector search, and governed reviews using Agent Framework, A2A and Memory Stores.
audience: [developer, security-reviewer, demo-presenter, ai-agent]
components: [api-functions, api-mcp, manufacturing-agent, finance-agent, people-agent, executive-agent, app, app-admin, app-manufacturing, seed-job, infra]
related: [../features/ai/foundry-agents.md, ../features/manufacturing/manufacturing-agent.md, ../services/manufacturing-agent.md, ../services/finance-agent.md, ../features/finance/ai-finance-manager.md, ../services/api-mcp.md, identity-and-auth.md, request-flows.md]
---

# AI architecture: Microsoft Foundry, agents, MCP tools and models

AdventureWorks uses AI for shopping, business chat, semantic search, content generation,
operational assistance and cross-department reviews. The models and agents share one
Microsoft Foundry account and project. MCP-enabled agents access business data using a
delegated user token or an allow-listed service identity. Other agents receive the data
they need from Azure Functions rather than calling business tools.

## Components

```mermaid
flowchart LR
  subgraph apps["Apps"]
    sf["Storefront chat,<br/>Help Me Choose, search"]
    adm["Business chat,<br/>AI generation"]
    mfg["Manufacturing agent control"]
    finui["AI Finance Manager control"]
    hrui["AI HR Assistant control"]
    exui["Business Reviews"]
  end

  subgraph fn["Azure Functions"]
    chat["AIAgentService<br/>/api/agent/chat"]
    gen["Generation services<br/>(orders, reviews, content, translation)"]
    fac["FoundryAgentClient"]
    srch["Semantic search"]
    mq["ManufacturingAgentQueueTrigger"]
    fq["Finance agent queue trigger"]
    pq["People agent queue trigger"]
    review["Review worker<br/>policy + Agent Framework workflow"]
  end

  subgraph foundry["Microsoft Foundry account + project"]
    defs["15 prompt agent definitions"]
    resp["Responses API<br/>/openai/v1/responses"]
    dep["Deployments: chat · embedding<br/>· optional gpt-image-2"]
    rai["RAI policy AdventureWorks-Eshop"]
    hosted["Hosted manufacturing-agent<br/>(Agent Framework, .NET 10)"]
    hostedFin["Hosted finance-agent<br/>(Agent Framework, .NET 10)"]
    hostedPeople["Hosted people-agent"]
    advisor["Hosted Executive Advisor"]
    specialist["Hosted Business Review Specialist"]
    memory["Memory Store<br/>approved procedural lessons"]
  end

  mcp["api-mcp /mcp"]
  sql[("Azure SQL<br/>VECTOR(1536)")]

  sf --> chat
  adm --> chat
  adm --> gen
  sf --> srch
  mfg -->|"mode config"| mq
  finui -->|"mode config, manual review"| fq
  hrui --> pq
  exui --> review
  chat --> fac
  gen --> fac
  fac -->|"GET definition"| defs
  fac -->|"POST"| resp
  resp --> dep
  resp -.->|"customer chat only"| rai
  resp -->|"tool calls with<br/>caller's token"| mcp
  srch -->|"embed query"| dep
  srch --> sql
  mq --> hosted
  hosted --> dep
  hosted -->|"managed-identity token"| mcp
  fq --> hostedFin
  hostedFin --> dep
  hostedFin -->|"managed-identity token"| mcp
  pq --> hostedPeople
  hostedPeople --> dep
  hostedPeople -->|"managed-identity token"| mcp
  review -->|"Responses: plan and synthesize"| advisor
  review -->|"A2A: approved aggregates"| specialist
  review -->|"Store and recall vetted lessons"| memory
  review -->|"Read scoped aggregates"| sql
  advisor --> dep
  specialist --> dep
  mcp --> sql
```

## Foundry account and models

- One `AIServices` account (local key auth disabled) and one project `av-aiproject-*`,
  provisioned by [`infra/modules/aiservices.bicep`](../../infra/modules/aiservices.bicep).
  The runtime managed identity has OpenAI User and AI Developer roles.
- Deployments are named by purpose, not model: **`chat`**, **`embedding`** and an optional
  **`gpt-image-2`** image deployment (created only when that model has quota).
  Each deployment uses one tenth of the available quota, except that `chat` gets at least
  150K tokens per minute (capped at the available quota): an agent's tool loop resends its
  growing context every round, so a single order-generation run can exceed a smaller budget.

### Model and quota selection (preup)

Before provisioning, [`scripts/hooks/preup.sh`](../../scripts/hooks/preup.sh) creates the
Foundry account, lists models with quota in `FOUNDRY_LOCATION`, and picks:

- **Chat:** ranked by model family (newest first), version date, size, SKU
  (GlobalStandard, then DataZone, then Standard) and capacity. Override with
  `CHAT_MODEL_NAME_REGEX`, `CHAT_MODEL_COST_TIER` (`economy`, `balanced` default,
  `premium`) or `CHAT_MODEL_MIN_CAPACITY`. `CHAT_MODEL_EXCLUDE_REGEX` (default
  `^gpt-6\.2-astra$`) skips models that return empty output through the Foundry
  project Responses endpoint used by every agent.
- **Embedding:** prefers a model whose name contains "small".
- **Image:** only `gpt-image-2`; otherwise no image deployment.

Choices are stored in the azd environment, and discovery is skipped once they are set.

## Agents

The `postprovision` hook runs [`scripts/utilities/create-foundry-agents.sh`](../../scripts/utilities/create-foundry-agents.sh),
which creates **15 Foundry prompt agents**. `postdeploy` re-runs it only when the agent scripts change, and the
Functions postdeploy hook writes the agent IDs into `AI_AGENT_*` app settings. The full
catalog (purpose, tools, caller) is in [Foundry agents](../features/ai/foundry-agents.md).

| Group | Examples | MCP tools |
| ----- | -------- | --------- |
| Chat | `eshop-chat-agent` (8 tools), `admin-chat-agent` (15 read tools) | Delegated user token |
| Help Me Choose | `eshop-help-me-choose-agent` | 4 public catalog tools, `products.read` service token |
| Data generation | Order (12 tools) and customer (2 tools) generation | Service token |
| Content | Product content, translation, reviews, email, promotions, catalog suggestions, cart recovery, manufacturing instructions | None (data passed in the prompt) |

Every MCP tool definition uses the server label `adventureworks_mcp` with an explicit
allow-list. The Foundry project has no DAB `/mcp` connection; DAB's native MCP endpoint is
available to MCP clients such as the MCP Inspector.

## How Functions calls an agent

`FoundryAgentClient` does not run agents by reference. For each request it:

1. Fetches (and caches) the agent definition: model, instructions and tools.
2. Fills Handlebars placeholders such as `{{userName}}` and `{{cultureId}}` itself.
3. Copies the tool list and injects the caller's MCP bearer token and W3C `traceparent`
   into the `adventureworks_mcp` tool headers — the cached definition is never changed.
4. POSTs to `{project}/openai/v1/responses` with `previous_response_id` for conversation
   continuity, auto-approving MCP approval requests for up to 10 rounds.

### Storefront chat sequence

```mermaid
sequenceDiagram
  autonumber
  actor C as Customer
  participant SPA as Storefront
  participant FN as Functions /api/agent/chat
  participant FD as Foundry Responses API
  participant MCP as api-mcp /mcp

  C->>SPA: "Where is my last order?"
  SPA->>FN: POST message + MCP-audience token
  FN->>FN: Validate token, resolve CustomerID,<br/>check conversation owner
  FN->>FD: POST /responses (eshop-chat-agent tools,<br/>token in tool headers,<br/>x-policy-id: AdventureWorks-Eshop)
  FD->>MCP: get_customer_orders (customer's token)
  MCP-->>FD: Only this customer's orders
  FD-->>FN: Answer
  FN-->>SPA: { response, toolsUsed, threadId, safety }
  SPA-->>C: Answer
```

The admin chat uses the same path with `admin-chat-agent`; it additionally requires an
internal caller with `sales.read`, and Functions checks the agent's tool list against
its 15 reviewed read-only tools.

## Guardrails

Customer chat sends the RAI policy **`AdventureWorks-Eshop`** in the `x-policy-id` header
on every request (the policy is not bound to the deployment). It blocks hate, sexual,
violence and self-harm content at medium severity, jailbreak attempts and protected text,
and uses the `AdventureWorks-Chat-CodeOutput` blocklist to stop code-like output. When a
Decision deployment exists, an intent gate answers clearly off-topic or unsafe messages
before the agent runs (see [Decision model gates](../features/ai/decision-model.md)). A block
returns a canned reply with `safety.source = "foundry"`. Separately, MCP ownership rules
stop a customer reading another customer's data. The storefront includes six "safety
demo" prompts that show both protections.

## Hosted manufacturing agent

The `manufacturing-agent` azd service is a Foundry **hosted agent** built with the
Microsoft Agent Framework on .NET 10 and the Responses protocol.

- `ManufacturingAgentQueueTrigger` calls `MANUFACTURING_AGENT_ENDPOINT` with an Entra
  token for `https://ai.azure.com` and a message `Mode=<Name> (<n>)`.
- The agent exchanges its managed identity for an MCP token at api-mcp (client
  `adventureworks-agents`). api-mcp only accepts principals listed in
  `MCP_TRUSTED_SERVICE_PRINCIPAL_IDS`, which `postdeploy` sets.
- **ReadOnly** and **ProposePending** use 5 read scopes and 18 read tools.
  **FullyAutonomous** adds `manufacturing.write` with `begin_manufacturing_run` and
  `place_supply_order`. api-mcp's autonomy guard only allows those two tools while the
  agent configuration is in FullyAutonomous mode with an unexpired auto-shutoff time.
- The agent returns JSON `{findingsSummary, toolsUsed, recommendedActions, actionsExecuted}`.
  In ProposePending mode, Functions turns each recommended action into a proposal that a
  person approves in the manufacturing portal.

See [request flows](request-flows.md#7-hosted-manufacturing-agent-run),
[manufacturing agent feature](../features/manufacturing/manufacturing-agent.md) and
[hosted agent service](../services/manufacturing-agent.md).

## Hosted AI Finance Manager

The `finance-agent` azd service is a second Foundry hosted agent with the same structure,
authentication and deployment as the Manufacturing agent.

- The finance agent queue trigger calls `FINANCE_AGENT_ENDPOINT` after a manual review
  request or when the `DatabaseChanges` handler sees cash fall below the configured floor
  or runway.
- **ReadOnly**, **ProposePending** and **Guided** use `mcp.access` and `finance.read` with
  10 read tools. **FullyAutonomous** adds `finance.write` and four action tools
  (`change_product_list_price`, `discontinue_product`, `adjust_promotion`,
  `set_store_credit_hold`), which api-mcp allows only while the finance agent is in
  FullyAutonomous mode with an unexpired auto-shutoff time.
- The agent separates timing effects from structural losses and returns root causes with
  evidence. In Guided mode a Decision model triages each proposal before a finance user
  approves it in the Business Management Portal.

See [AI Finance Manager feature](../features/finance/ai-finance-manager.md) and
[hosted agent service](../services/finance-agent.md).

## Hosted AI HR Assistant

The `people-agent` service reviews staffing coverage and timecard exceptions. A
manual review, scheduled roster, exception or accepted departmental hand-off can
queue a run. Read-only mode reports findings, proposal mode requires a person to
approve actions, and bounded autonomous mode permits approved staffing and clean
timecard workflows. It cannot change pay. Manufacturing sees permitted staffing
information, not compensation or HR records. See the [AI HR Assistant service](../services/people-agent.md)
and [department-owned hand-offs](../features/people/governed-collaboration.md).

## Executive Advisor and native A2A reviews

Functions hosts the checkpointed Microsoft Agent Framework graph. It validates the
initiator's scope, records executive authorization and receiver decisions, and sends
no departmental request before the required decisions. For each authorized branch,
it reads SQL aggregates and invokes the corresponding skill on the Foundry-hosted
`review-specialist` through agent-card discovery and A2A JSON-RPC `SendMessage`.
This is not a call to the operational Manufacturing, Finance or People agent.

The separate `executive-agent` uses Responses for planning and synthesis. It receives
only scoped context and findings. Functions reconciles costs, authorizes a local
sensitivity calculation and owns all business workflow state. Endorsements and
departmental acceptance do not change operational records. The Foundry Memory Store
holds approved procedural lessons; Functions' source index controls recall and
retirement. There is no shared chat transcript, Foundry-managed approval, or visual
Foundry workflow in the dispatch path.

See [governed business reviews](../features/executive/business-reviews.md) for role
boundaries, missing evidence and a walkthrough.

## Embeddings and vector search

The database stores `VECTOR(1536)` embeddings for product descriptions, translated product
names and review comments, seeded from CSV files by the seed job.
`POST /api/search/semantic` (public) embeds the query with the `embedding` deployment and
runs three parallel `VECTOR_DISTANCE('cosine', …)` queries — descriptions and names in the
requested culture, plus reviews — then merges the results. Admin utilities can regenerate
embeddings. See [data stores](data-stores.md#ai-additions).

## Telemetry

Functions records `Foundry.Responses.Completed` events, input and output token metrics per
agent, and chat events such as `Agent.ChatRequest` and `Agent.GuardrailBlocked` in
Application Insights. The `traceparent` header links agent tool calls to api-mcp traces.

## Related documentation

- [Foundry agents](../features/ai/foundry-agents.md)
- [Identity and authentication](identity-and-auth.md)
- [api-mcp service](../services/api-mcp.md)
- [TOOL_SCOPE_MATRIX.md](../features/mcp-oauth/TOOL_SCOPE_MATRIX.md)
- [AI chat MCP testing](../testing/AI_CHAT_MCP_TESTING.md)
