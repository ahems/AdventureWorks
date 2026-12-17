---
title: "AdventureWorks: Azure AI e-commerce & manufacturing demo"
summary: An end-to-end Azure demo built on the AdventureWorks sample database — a storefront, Business Management Portal and Manufacturing Portal, with Microsoft Foundry agents and governed cross-department business reviews.
audience: [developer, operator, demo-presenter, security-reviewer, ai-agent]
components: [app, app-admin, app-manufacturing, api, api-functions, api-mcp, mcp-inspector, manufacturing-agent, finance-agent, people-agent, executive-agent, seed-job, infra]
related: [QUICKSTART.md, docs/README.md, docs/overview/feature-catalog.md, docs/architecture/system-overview.md, llms.txt]
---

# AdventureWorks: Azure AI e-commerce & manufacturing demo

AdventureWorks is a complete, deployable Azure demo that turns the classic
[AdventureWorks sample database](https://learn.microsoft.com/sql/samples/adventureworks-install-configure)
into a modern, AI-powered business: a public online bike shop, the AdventureWorks Business Management
Portal and the Manufacturing Portal, all sharing one Azure SQL database. It shows how Data API Builder,
Azure Functions, a self-contained OAuth 2.1 + Model Context Protocol (MCP) server, Microsoft Foundry
agents and Azure Web PubSub fit together with managed identities and private networking — and it all
deploys with a single `azd up`.

### Storefront

[![Shop for mountain bikes, search in plain language, sign in, and ask the shopping assistant](docs/adventureworks-demo.gif)](docs/adventureworks-demo.webm)

### Business Management Portal

[![Ken signs in, scopes an Executive Advisor review and inspects the departmental findings](docs/tours/business-persona.gif)](docs/apps/admin-portal.md#recorded-tours)

### Manufacturing Portal

[![Peter signs in, inspects a mountain bike’s bill of materials, and opens the AI Manufacturing Agent](docs/tours/manufacturing-persona.gif)](docs/apps/manufacturing-portal.md#recorded-tours)

### Watch a short tour

| Video | What to look for |
| --- | --- |
| [Storefront · 56 seconds](docs/adventureworks-demo.webm) | Browse mountain bikes, search in plain language, then sign in as an existing demo customer and ask the AI Shopping Assistant to compare trail bikes. AI wait times are shortened in the clip. |
| [Manufacturing Portal · 40 seconds](docs/manufacturing-tour.webm) | Follow a Mountain-100 from its parts list to final assembly. See the AI Manufacturing Agent’s approval options and Peter’s view of a cross-department review. |
| [AdventureWorks Business Management Portal · 41 seconds](docs/business-tour.webm) | Follow Ken’s AI Executive Advisor review from scope to findings. All three departments reported, but gaps in the evidence prevented a complete reconciliation. |

More animated walkthroughs: [Sales, Marketing and Purchasing](docs/tours/commerce.md),
[Finance, People and IT](docs/tours/finance-people-it.md), and
[Manufacturing engineering and operations](docs/apps/manufacturing-portal.md#recorded-tours).
The [presenter walkthrough](docs/overview/demo-walkthrough.md) shows how to try these flows with the seeded employees.

## What you can explore

A one-line tour of the main capabilities. The [feature catalog](docs/overview/feature-catalog.md)
lists every user-visible feature with its route, backend and documentation page.

- **Storefront** ([docs](docs/apps/storefront.md)) — catalog browsing in 23 locales and multiple
  currencies, AI semantic search, a "Help me choose" product wizard, product comparison, guest cart
  that merges on sign-in, checkout, order tracking, PDF receipts, returns and a signed-in AI shopping
  assistant.
- **Business Management Portal** ([docs](docs/apps/admin-portal.md)) — dashboard with an AI business assistant,
  product and category management with AI-generated copy, images and translations, customers, orders
  and the simulated order pipeline, review moderation, AI promotions, profitability reports and an
  AI-driven Order Simulator. Role-gated workspaces add Finance (cash ledger and AI Finance Manager),
  People (staffing, timecards, payroll and AI HR Assistant) and Executive (governed business reviews).
- **Manufacturing portal** ([docs](docs/apps/manufacturing-portal.md)) — seven stages (Define,
  Engineer, Plan, Execute, Supply, Receive, Warehouse) covering bills of materials, routings, work
  orders, a live shop-floor simulation, purchase orders, inventory, costing and warehouse operations.
- **AI and agents** ([docs](docs/architecture/ai-architecture.md)) — Foundry prompt agents for chat
  and generation; hosted Manufacturing, Finance and People agents with scoped automation; and an
  [Executive Advisor](docs/features/executive/business-reviews.md) that uses approved, aggregate
  evidence from a read-only A2A specialist. Azure Functions owns approvals and policy enforcement,
  and Foundry Memory Stores hold approved procedural lessons, not shared transcripts.
- **MCP server** ([docs](docs/services/api-mcp.md)) — MCP tools with per-tool OAuth scopes,
  ownership checks and confirmation prompts for destructive actions; explore them with the bundled
  [MCP Inspector](docs/apps/mcp-inspector.md).
- **Real-time updates** ([docs](docs/architecture/realtime-eventing.md)) — server mutations push events
  through Azure Web PubSub so all three apps refresh instantly, with no polling.
- **Identity** ([docs](docs/architecture/identity-and-auth.md)) — passwordless managed identities for
  every Azure resource, and audience-bound OAuth tokens for application users.

## Architecture at a glance

```mermaid
flowchart LR
    subgraph Users
        Shopper["Shopper (browser)"]
        Staff["Business / manufacturing staff"]
        Agent["MCP clients and agents"]
    end
    subgraph Frontends
        SWA["Storefront (Static Web App)"]
        Admin["Business Management Portal (Container App)"]
        Mfg["Manufacturing portal (Container App)"]
        Insp["MCP Inspector (Container App)"]
    end
    subgraph Backends
        DAB["Data API Builder: GraphQL / REST / MCP"]
        Func["Azure Functions (Flex Consumption)"]
        MCP["api-mcp: OAuth server + MCP tools"]
    end
    subgraph Data["Data and platform services"]
        SQL[("Azure SQL (private)")]
        Store[("Storage: queues, tables, blobs")]
        WPS["Web PubSub"]
        Foundry["Foundry prompt and hosted agents"]
        Specialist["Foundry-hosted A2A specialist"]
        Memory["Foundry Memory Store"]
    end
    Shopper --> SWA
    Staff --> Admin
    Staff --> Mfg
    Agent --> Insp
    SWA & Admin & Mfg --> DAB
    SWA & Admin & Mfg --> Func
    SWA & Admin & Mfg -.->|"sign-in"| MCP
    Insp --> MCP
    DAB --> SQL
    Func --> SQL
    Func --> Store
    Func --> Foundry
    Func -->|"Approved aggregate review tasks"| Specialist
    Func -->|"Approved procedural lessons"| Memory
    Foundry --> MCP
    MCP --> SQL
    Func -->|"push events"| WPS
    WPS -.->|"WebSocket"| SWA & Admin & Mfg
```

The demo deploys these Azure services (details in
[System overview](docs/architecture/system-overview.md) and
[Azure resources](docs/reference/azure-resources.md)):

- **Frontends:** the storefront on Azure Static Web Apps; the Business Management Portal, Manufacturing Portal and
  MCP Inspector on Azure Container Apps.
- **Data API Builder (DAB)** on Container Apps — GraphQL, REST and an MCP endpoint over the
  AdventureWorks schema, with JWT role-based permissions.
- **Azure Functions on Flex Consumption** — .NET 10 isolated-worker functions (HTTP, queue, timer,
  Event Hubs and Durable) for business logic, AI calls and simulations. SQL change notifications and
  new-order processing arrive through Azure SQL Change Event Streaming and Event Hubs, so the app
  scales to zero when idle.
- **api-mcp** on Container Apps — a self-contained OpenIddict OAuth authorization server that signs
  in AdventureWorks database users and issues resource-bound tokens, plus the MCP tool server.
- **Microsoft Foundry** — chat and embedding model deployments, prompt agents and five hosted
  agents, including the Executive Advisor and its A2A specialist.
- **Platform services** — Azure SQL Database (serverless, private endpoint only), Storage (queues,
  tables, blobs, file share), Web PubSub, Azure Communication Services email, Key Vault (OAuth signing
  certificate), Container Registry, Application Insights and Log Analytics.
- **Networking** — a virtual network with private endpoints for SQL, Storage and Key Vault;
  Container Apps and Functions are VNet-integrated.
- **Seed job** — a Container Apps job that loads the AdventureWorks data, AI-generated product images
  and demo extensions after provisioning.

### Ideal production reference architecture

The diagram below is the **target production architecture** for a solution like this, modeled on the
[Baseline Microsoft Foundry chat reference architecture](https://learn.microsoft.com/azure/architecture/ai-ml/architecture/baseline-openai-e2e-chat).
The demo already implements its virtual network, private endpoints and managed identities; the
reference adds production edge and egress controls (such as Application Gateway with WAF and Azure
Firewall) that a demo does not need.

![AdventureWorks ideal production reference architecture on Azure](docs/AdventureWorks-Reference-Architecture.svg)

## azd services

[`azure.yaml`](azure.yaml) defines these services for `azd up` / `azd deploy`:

| Service | Folder | Azure host | Purpose |
| --- | --- | --- | --- |
| `app` | [`app/`](app/README.md) | Static Web App | Public storefront (React + Vite) |
| `app-admin` | [`app-admin/`](app-admin/README.md) | Container App | AdventureWorks Business Management Portal |
| `app-manufacturing` | [`app-manufacturing/`](app-manufacturing/README.md) | Container App | Manufacturing and supply-chain portal |
| `mcp-inspector` | [`mcp-inspector/`](mcp-inspector/README.md) | Container App | Browser MCP Inspector for api-mcp and DAB MCP |
| `api` | [`api/`](api/README.md) | Container App | Data API Builder (GraphQL / REST / MCP) |
| `api-functions` | [`api-functions/`](api-functions/README.md) | Function App (Flex Consumption) | Business logic, AI, simulations, real-time push |
| `api-mcp` | [`api-mcp/`](api-mcp/README.md) | Container App | OAuth authorization server and MCP tools |
| `manufacturing-agent` | [`manufacturing-agent/mcp-tools/`](manufacturing-agent/mcp-tools/README.md) | Foundry hosted agent | Autonomous manufacturing agent |
| `finance-agent` | [`finance-agent/`](finance-agent/README.md) | Foundry hosted agent | AI Finance Manager (cash review and finance actions) |
| `people-agent` | [`people-agent/`](people-agent/README.md) | Foundry hosted agent | AI HR Assistant (staffing and timecard review) |
| `executive-agent` | [`Executive.Host/`](executive-agent/Executive.Host/README.md) | Foundry hosted agent | Executive Advisor (review plans and synthesis over Responses) |
| `review-specialist` | [`Review.Specialist/`](executive-agent/Review.Specialist/) | Foundry hosted agent | Read-only departmental analysis over A2A |

The [seed job](seed-job/README.md) is provisioned by Bicep and started by a deployment hook; it is not
an azd service.

## Repository layout

| Path | Contents |
| --- | --- |
| `app/`, `app-admin/`, `app-manufacturing/` | The three React + TypeScript + Vite frontends |
| `mcp-inspector/` | MCP Inspector container with an authenticating gateway |
| `api/` | Data API Builder configuration and container |
| `api-functions/`, `api-functions.Tests/` | Azure Functions app and its tests |
| `api-mcp/` | OAuth server, MCP tools and tests |
| `manufacturing-agent/` | Hosted Manufacturing agent (Foundry `azure.ai.agent`) |
| `finance-agent/` | Hosted AI Finance Manager agent (Foundry `azure.ai.agent`) |
| `people-agent/` | Hosted AI HR Assistant |
| `executive-agent/` | Executive Advisor, A2A specialist, Agent Framework review workflow and tests |
| `seed-job/` | Database seed container, SQL scripts and CSV data |
| `infra/` | Bicep modules and the least-privilege deployer role |
| `scripts/` | azd hooks, Foundry agent creation, utilities, data-management exports and data generators |
| `tests/` | Auth, script and end-to-end test suites |
| `docs/` | Documentation, demo video and architecture diagram |

`scripts/generators/` holds one-off data generators used to build the seed data: category,
subcategory, product-name and special-offer translations, review embeddings, reviews with embeddings
and component costs. See [scripts/README.md](scripts/README.md).

## Deploy it

You need an Azure subscription, the Azure Developer CLI (azd) with the `azure.ai.agents` extension,
the Azure CLI, Node.js and the .NET 10 SDK. Then:

```bash
azd env new adventureworks123
azd env set AZURE_LOCATION eastus2
azd env set FOUNDRY_LOCATION swedencentral
azd up --no-prompt
```

The [Quickstart](QUICKSTART.md) covers prerequisites, deployer permissions, what each deployment hook
does, monitoring the asynchronous seed job, demo sign-ins and clean-up.

**Idle cost:** the environment is not free when idle. Functions scales to zero and the serverless
database can auto-pause, but resources such as the Event Hubs Standard namespace have a fixed
hourly cost. Run
`azd down --no-prompt` when you are finished.

## Documentation

| Start here | |
| --- | --- |
| [Quickstart](QUICKSTART.md) | Deploy, sign in and explore |
| [Demo walkthrough](docs/overview/demo-walkthrough.md) | A scripted 15–30 minute demo |
| [What it demonstrates](docs/overview/what-it-demonstrates.md) | Azure patterns and application behavior |
| [Feature catalog](docs/overview/feature-catalog.md) | Every feature, route and backend |
| [System overview](docs/architecture/system-overview.md) | Components and how they connect |
| [Storefront](docs/apps/storefront.md) · [Business Management Portal](docs/apps/admin-portal.md) · [Manufacturing Portal](docs/apps/manufacturing-portal.md) · [MCP Inspector](docs/apps/mcp-inspector.md) | The four user interfaces |
| [Documentation hub](docs/README.md) | All documentation by topic |
| [Glossary](docs/glossary.md) | Terms used across the docs |
| [llms.txt](llms.txt) | Machine-readable index for AI agents |

## How it was built

Everything in this repository — code, infrastructure, scripts, tests and documentation — was created
with AI assistance using GitHub Copilot in agent mode.

## License

See [LICENSE](LICENSE).
