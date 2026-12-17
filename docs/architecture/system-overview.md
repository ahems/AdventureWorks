---
title: AdventureWorks system architecture overview
summary: Every component of the AdventureWorks Azure demo — three web apps, Data API Builder, Azure Functions, the OAuth/MCP server, Foundry agents, Azure SQL and supporting services — with hosting, identity, scaling and how they talk to each other.
audience: [developer, operator, demo-presenter, security-reviewer, ai-agent]
components: [app, app-admin, app-manufacturing, api, api-functions, api-mcp, mcp-inspector, manufacturing-agent, finance-agent, people-agent, executive-agent, seed-job, infra]
related: [request-flows.md, realtime-eventing.md, data-stores.md, identity-and-auth.md, ai-architecture.md, networking.md, ../reference/azure-resources.md]
---

# AdventureWorks system architecture overview

AdventureWorks is a demo e-commerce and manufacturing business running entirely on
Azure. Three browser apps talk to two data APIs (a code-free Data API Builder and a
custom Azure Functions app), an OAuth/MCP server issues user tokens and exposes AI
tools, Microsoft Foundry hosts the AI agents, and everything stores data in Azure SQL
and Azure Storage. Azure Web PubSub pushes live changes back to the browsers so no
page needs to poll.

This page is the map. Each linked page goes deeper.

## Components at a glance

| Component | What it does | Source | Detail |
| --------- | ------------ | ------ | ------ |
| Storefront | Customer shop: browse, search, cart, checkout, account, AI assistant (23 locales) | [`app/`](../../app/) | [Storefront](../apps/storefront.md) |
| Business Management Portal | Commerce operations and role-gated Finance, People and Executive workspaces | [`app-admin/`](../../app-admin/) | [Business Management Portal](../apps/admin-portal.md) |
| Manufacturing portal | Shop floor, planning, supply chain, warehouse, AI agent control | [`app-manufacturing/`](../../app-manufacturing/) | [Manufacturing portal](../apps/manufacturing-portal.md) |
| DAB API | Data API Builder: REST, GraphQL and MCP over 70 entities (66 tables + 4 views) | [`api/`](../../api/) | [DAB API](../services/dab-api.md) |
| Functions API | .NET 10 Azure Functions for business logic, simulations, agent governance and eventing | [`api-functions/`](../../api-functions/) | [Functions](../services/functions.md) |
| OAuth + MCP server | OpenIddict authorization server and scoped MCP tools | [`api-mcp/`](../../api-mcp/) | [api-mcp](../services/api-mcp.md) |
| MCP Inspector | Hosted, authenticated MCP Inspector for the two MCP endpoints | [`mcp-inspector/`](../../mcp-inspector/) | [MCP Inspector](../apps/mcp-inspector.md) |
| Manufacturing agent | Foundry hosted agent that analyses and acts on manufacturing state | [`manufacturing-agent/`](../../manufacturing-agent/) | [Manufacturing agent](../services/manufacturing-agent.md) |
| Finance agent | Foundry hosted AI Finance Manager that reviews cash and proposes or takes finance actions | [`finance-agent/`](../../finance-agent/) | [Finance agent](../services/finance-agent.md) |
| People agent | Foundry hosted AI HR Assistant for staffing and timecards | [`people-agent/`](../../people-agent/) | [People agent](../services/people-agent.md) |
| Executive Advisor and Business Review Specialist | Responses planning and synthesis, plus read-only A2A analysis of approved aggregate data | [`executive-agent/`](../../executive-agent/) | [Governed business reviews](../features/executive/business-reviews.md) |
| Foundry agents | 15 prompt agents (chat, search, generation) | [`scripts/utilities/agents/`](../../scripts/utilities/agents/) | [Foundry agents](../features/ai/foundry-agents.md) |
| Seed job | Container Apps Job that creates the schema, loads data and grants runtime SQL access | [`seed-job/`](../../seed-job/) | [Seed job](../services/seed-job.md) |
| Infrastructure | Bicep modules and azd hooks | [`infra/`](../../infra/), [`scripts/hooks/`](../../scripts/hooks/) | [Deployment](../operations/deployment.md) |

## System context (C4 container view)

```mermaid
flowchart LR
  customer(["Customer"])
  employee(["Employee"])
  engineer(["Manufacturing engineer"])

  subgraph web["Browser apps"]
    app["Storefront<br/>Static Web App"]
    admin["Business Management Portal<br/>Container App"]
    mfg["Manufacturing portal<br/>Container App"]
    insp["MCP Inspector<br/>Container App"]
  end

  subgraph apis["APIs"]
    dab["DAB API<br/>REST · GraphQL · /mcp"]
    func["Functions API<br/>Flex Consumption"]
    mcp["api-mcp<br/>OAuth server + MCP tools"]
  end

  subgraph ai["Microsoft Foundry"]
    agents["15 Foundry agents<br/>Responses API"]
    hosted["Hosted Manufacturing,<br/>Finance and People agents"]
    advisor["Executive Advisor<br/>Responses API"]
    specialist["Business Review Specialist<br/>A2A"]
    memory["Procedural lessons<br/>Memory Store"]
    models["Model deployments<br/>chat · embedding"]
  end

  subgraph data["Data and messaging"]
    sql[("Azure SQL<br/>AdventureWorks")]
    storage[("Azure Storage<br/>queues · tables · blobs")]
    wps["Azure Web PubSub"]
    evh["Azure Event Hubs<br/>sql-changes"]
    kv[("Key Vault<br/>mcp-signing cert")]
    acs["Communication Services<br/>email"]
  end

  customer --> app
  employee --> admin
  employee --> insp
  engineer --> mfg

  app -->|"sign-in / tokens"| mcp
  admin -->|"PKCE sign-in"| mcp
  mfg -->|"PKCE sign-in"| mcp
  insp -->|"PKCE sign-in"| mcp

  app --> dab
  admin --> dab
  mfg --> dab
  app --> func
  admin --> func
  mfg --> func
  insp -->|"MCP proxy"| mcp
  insp -->|"MCP proxy"| dab

  dab --> sql
  func --> sql
  func --> storage
  sql -->|"Change Event Streaming"| evh
  evh -->|"DatabaseChanges trigger"| func
  func -->|"publish events"| wps
  wps -.->|"WebSocket push"| app
  wps -.->|"WebSocket push"| admin
  wps -.->|"WebSocket push"| mfg
  func -->|"Responses API"| agents
  func -->|"invoke"| hosted
  func -->|"Plan and synthesize"| advisor
  func -->|"Approved review evidence"| specialist
  func -->|"Curate and recall"| memory
  agents --> models
  agents -->|"delegated MCP calls"| mcp
  hosted -->|"MCP calls"| mcp
  mcp -->|"service-token proxy"| func
  mcp --> sql
  mcp --> storage
  mcp --> kv
  func --> acs
```

Key points:

- **Browsers never touch SQL or Storage directly.** They call DAB for table-shaped data
  and Functions for business logic; both validate a token issued by api-mcp.
- **api-mcp is both the identity provider and an API.** It signs user tokens for three
  audiences (MCP, DAB, Functions) and serves the MCP tools used by agents.
- **Functions is the integration hub.** It owns queues, timers and the Change Event Streaming
  Event Hubs trigger (which also starts new-order processing), calls
  Foundry, sends email and publishes Web PubSub events.
- **Agents have different trust models.** Interactive chat delegates the user's MCP token.
  Operational agents exchange a managed identity for scoped tool access. For governed business
  reviews, Functions runs the Agent Framework workflow and authorizes every dispatch; the
  Advisor and specialist receive only supplied data and have no business tools.

See [request flows](request-flows.md) for step-by-step sequences.

## azd services

`azd deploy` deploys the services defined in [`azure.yaml`](../../azure.yaml):

| Service | Path | Host | Build and deploy |
| ------- | ---- | ---- | ---------------- |
| `api` | `api/` | Azure Container Apps | Remote build in ACR (DAB image plus `dab-config.json`) |
| `api-functions` | `api-functions/` | Azure Functions Flex Consumption | .NET publish package; no container image |
| `api-mcp` | `api-mcp/` | Azure Container Apps | Docker remote build in ACR |
| `app` | `app/` | Azure Static Web Apps | Local Vite build via `app/scripts/build-with-env.sh`, then upload |
| `app-admin` | `app-admin/` | Azure Container Apps | Docker remote build in ACR |
| `app-manufacturing` | `app-manufacturing/` | Azure Container Apps | Docker remote build in ACR |
| `mcp-inspector` | `mcp-inspector/` | Azure Container Apps | Docker remote build in ACR |
| `manufacturing-agent` | `manufacturing-agent/mcp-tools/src/mcp-tools/` | Foundry hosted agent (`host: azure.ai.agent`) | .NET 10 hosted agent, Responses protocol |
| `finance-agent` | `finance-agent/src/finance-agent/` | Foundry hosted agent (`host: azure.ai.agent`) | .NET 10 hosted agent, Responses protocol |
| `people-agent` | `people-agent/src/people-agent/` | Foundry hosted agent | .NET 10 hosted agent, Responses protocol |
| `executive-agent` | `executive-agent/Executive.Host/` | Foundry hosted agent | .NET 10 hosted agent, Responses protocol |
| `review-specialist` | `executive-agent/Review.Specialist/` | Foundry hosted agent | .NET 10 hosted agent, native A2A |

The **seed job is not an azd service.** The `postprovision` hook builds its image with
`az acr build` and starts the Container Apps Job asynchronously. Later runs use
`SEED_SKIP_EXISTING=true`. See [seed job](../services/seed-job.md).

## Deployment topology

```mermaid
flowchart TB
  subgraph rg["Resource group"]
    subgraph vnet["Virtual network 10.42.0.0/16"]
      subgraph aca["Container Apps environment (VNet-injected, external ingress)"]
        dabc["av-api-* (DAB)"]
        mcpc["av-mcp-* (api-mcp)"]
        adminc["app-admin"]
        mfgc["app-manufacturing"]
        inspc["mcp-inspector"]
        seed["Seed job (manual trigger)"]
      end
      flex["Function App (Flex Consumption, VNet integration)"]
      pe["Private endpoints<br/>SQL · blob · queue · table · file · Key Vault"]
    end
    swa["Static Web App (Standard)"]
    sql[("Azure SQL serverless")]
    st[("Storage account")]
    kv[("Key Vault")]
    acr["Container Registry (Basic)"]
    wps["Web PubSub (Free)"]
    evh["Event Hubs (Standard)<br/>sql-changes"]
    acs["Communication Services"]
    foundry["Foundry account + project"]
    law["Log Analytics + Application Insights"]
    hm["Azure Monitor health model (preview)"]
  end

  pe --- sql
  pe --- st
  pe --- kv
  aca --> pe
  flex --> pe
  acr -->|"image pull (managed identity)"| aca
  sql -->|"Change Event Streaming"| evh
  evh --> flex
  flex --> wps
  flex --> foundry
  flex --> acs
  aca --> law
  flex --> law
  hm -.->|"Resource Health, metrics, logs"| law
```

Network details are in [networking](networking.md); every resource and its SKU is in the
[Azure resource reference](../reference/azure-resources.md).

## Hosting, scaling and ports

| Workload | Size | Replicas / instances | Port |
| -------- | ---- | -------------------- | ---- |
| Functions (Flex Consumption FC1, .NET 10 isolated) | 2048 MB instance memory | Up to 5 instances; no always-ready instances (scales to zero) | HTTPS |
| DAB (`api`) | 2 vCPU / 4 GiB | 0–3 | 80 |
| api-mcp | 1 vCPU / 2 GiB | 0–1 | 8080 |
| Business Management Portal | 0.25 vCPU / 0.5 GiB | 0–3 | 80 |
| Manufacturing portal | 0.25 vCPU / 0.5 GiB | 0–3 | 80 |
| MCP Inspector | 0.25 vCPU / 0.5 GiB | 0–1 | 80 (nginx; internal gateway on 127.0.0.1:6274) |
| Seed job | 2 vCPU / 4 GiB | Manual trigger, 2,000 s timeout, no retries | — |
| Storefront | Static Web Apps Standard (East US 2) | Managed | HTTPS |
| Hosted agents | 0.5 vCPU / 1 GiB each | Managed by Foundry | HTTPS (Responses or A2A) |

Container Apps scale to zero when idle, so the first request after a quiet period can be
slow while a replica starts.

Azure SQL is a serverless General Purpose database (`GP_S_Gen5_4`, minimum 0.5 vCore,
auto-pause after 15 minutes). See [data stores](data-stores.md).

## Managed identities

Two user-assigned managed identities (UAMI) are used for Azure resource access. Neither
is an application user; app users are covered in [identity and authentication](identity-and-auth.md).

| Identity | Used by | Grants |
| -------- | ------- | ------ |
| Runtime UAMI (`av-identity-*`) | DAB, Functions, api-mcp, admin, manufacturing and inspector apps, Static Web App | SQL runtime user (reader, writer, execute), Storage data roles, Event Hubs Data Sender and Receiver on `sql-changes` (also the SQL server's identity for Change Event Streaming), Web PubSub Service Owner, Communication Services, Foundry, Key Vault Secrets User, ACR pull |
| Seed UAMI (`av-seed-identity-*`) | Seed job | Microsoft Entra admin of the SQL server, ACR pull |

The seed job connects as the SQL admin, creates the schema and grants the runtime
identity its database roles by SID. Runtime services connect with
`Authentication=Active Directory Default`, so no SQL passwords exist.

## Deployment lifecycle (summary)

```mermaid
flowchart LR
  preup["preup<br/>model + quota selection"] --> prov["provision<br/>Bicep"]
  prov --> postprov["postprovision<br/>RBAC, Key Vault cert,<br/>seed job start, Foundry agents"]
  postprov --> predeploy["predeploy<br/>storefront config"]
  predeploy --> deploy["deploy<br/>Application and hosted-agent services"]
  deploy --> postdeploy["postdeploy<br/>OAuth redirects, agent endpoint,<br/>MCP trust"]
  postdeploy --> postup["postup<br/>ensure hosted agents,<br/>SQL public access off, URLs"]
```

All hooks are bash scripts in [`scripts/hooks/`](../../scripts/hooks/). The full
lifecycle is in [deployment](../operations/deployment.md).

## Related documentation

- [Request flows](request-flows.md)
- [Real-time eventing](realtime-eventing.md)
- [Data stores](data-stores.md)
- [Identity and authentication](identity-and-auth.md)
- [AI architecture](ai-architecture.md)
- [Networking](networking.md)
- [DAB naming conventions](dab-naming-conventions.md)
- [Glossary](../glossary.md)
