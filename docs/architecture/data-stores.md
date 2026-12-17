---
title: AdventureWorks data stores — Azure SQL, Azure Storage and Durable Functions state
summary: Where AdventureWorks keeps its data — the AdventureWorks Azure SQL schemas with AI vector columns and eventing objects, the Event Hubs stream for SQL change events, Azure Storage queues, tables, blobs and file share, and Durable Functions task hub state — and the rules for provisioning them.
audience: [developer, operator, ai-agent]
components: [api, api-functions, api-mcp, seed-job, infra]
related: [../reference/storage-resources.md, ../reference/dab-entities.md, realtime-eventing.md, networking.md, ../services/seed-job.md, ../features/monitoring/HEALTH_DIAGNOSTICS.md]
---

# AdventureWorks data stores — Azure SQL, Azure Storage and Durable Functions state

AdventureWorks keeps business records (products, customers, orders, production, purchasing)
in **Azure SQL** using the classic AdventureWorks schema plus AI additions. Fast-changing
simulation and configuration state, work queues, files and Durable Functions history live
in **Azure Storage**. Both are private (reachable only through the virtual network) and
both are accessed with managed identity — there are no passwords or account keys.

## Overview

```mermaid
flowchart LR
  subgraph clients["Runtime services"]
    dab["DAB API"]
    fn["Functions API"]
    mcp["api-mcp"]
    seed["Seed job"]
  end

  subgraph sql["Azure SQL database"]
    biz[("AdventureWorks schemas<br/>Person · Sales · Production<br/>Purchasing · HumanResources · Finance")]
    ai[("AI columns + views<br/>VECTOR(1536)")]
    evt[("Eventing<br/>Change Event Streaming")]
  end

  evh[["Event Hubs<br/>sql-changes"]]

  subgraph st["Azure Storage account"]
    q[["Application queues + poison queues"]]
    t[("Application state + MCP Tasks")]
    b[("Blobs<br/>receipts · locales · releases · review checkpoints")]
    f[("File share<br/>seed-job-logs")]
    d[("Durable task hub<br/>AdventureWorksFunctions")]
  end

  dab --> biz
  dab --> ai
  fn --> biz
  fn --> ai
  fn --> evt
  evt -->|"CES CloudEvents"| evh
  evh -->|"DatabaseChanges trigger"| fn
  fn --> q
  fn --> t
  fn --> b
  fn --> d
  fn -->|"read logs"| f
  mcp --> biz
  mcp -->|"MCP Tasks"| t
  seed -->|"schema, data, grants"| sql
  seed -->|"write logs"| f
```

## Azure SQL database

A serverless General Purpose database (`GP_S_Gen5_4`, 0.5 vCore minimum, auto-pause after
15 minutes, 32 GB) with Microsoft Entra-only authentication. The [seed job](../services/seed-job.md)
creates every object and loads the data; nothing is created at application runtime.

### Main schemas

```mermaid
erDiagram
  PERSON ||--o| CUSTOMER : "is a"
  PERSON ||--o{ EMAIL_ADDRESS : has
  PERSON ||--o{ PERSON_PHONE : has
  CUSTOMER ||--o{ SALES_ORDER_HEADER : places
  SALES_ORDER_HEADER ||--|{ SALES_ORDER_DETAIL : contains
  PRODUCT ||--o{ SALES_ORDER_DETAIL : "sold as"
  PRODUCT }o--|| PRODUCT_SUBCATEGORY : "belongs to"
  PRODUCT_SUBCATEGORY }o--|| PRODUCT_CATEGORY : "belongs to"
  PRODUCT ||--o{ PRODUCT_INVENTORY : "stocked in"
  PRODUCT ||--o{ PRODUCT_REVIEW : reviewed
  PRODUCT ||--o{ WORK_ORDER : manufactured
  WORK_ORDER ||--o{ WORK_ORDER_ROUTING : "routed through"
  PRODUCT ||--o{ PRODUCT_VENDOR : "supplied by"
  VENDOR ||--o{ PURCHASE_ORDER_HEADER : receives
  PURCHASE_ORDER_HEADER ||--|{ PURCHASE_ORDER_DETAIL : contains
  PERSON ||--o| EMPLOYEE : "is a"
```

| Schema | Holds | Examples |
| ------ | ----- | -------- |
| `Person` | People, contact details, addresses, passwords, password-reset tokens | `Person`, `EmailAddress`, `PersonPhone`, `Address`, `Password`, `PasswordResetToken` |
| `Sales` | Customers, stores, orders, carts, offers, discount codes, currencies | `Customer`, `SalesOrderHeader`, `SalesOrderDetail`, `ShoppingCartItem`, `SpecialOffer`, `GuestCartSession`, `DiscountCode` |
| `Production` | Catalog, inventory, bills of materials, work orders, reviews | `Product`, `ProductInventory`, `BillOfMaterials`, `WorkOrder`, `ProductReview`, `ProductReviewReply`, `ProductReviewVote` |
| `Purchasing` | Vendors and purchase orders | `Vendor`, `ProductVendor`, `PurchaseOrderHeader` |
| `HumanResources` | Employees, department-based roles, shifts and pay history | `Employee`, `EmployeeDepartmentHistory`, `EmployeePayHistory`, `Shift` |
| `People` | Timekeeping, rosters and payroll | `Timecard`, `RosterAssignment`, `PayPeriod`, `PayrollLine` |
| `Finance` | Demo cash ledger posted by the simulators, B2B credit holds and reporting views | `Account`, `CashLedger`, `StoreAccountStatus`, `vCashLedgerDetail`, `usp_PostCashEntry` |
| `dbo` | Utility procedures | `uspFindDateHighWatermark`, `uspShiftDatesForward` |

Most tables are exposed through DAB as 70 entities (66 tables + 4 views); see the
[DAB entity reference](../reference/dab-entities.md). `Person.Address` is not, because its
`geography` column is unsupported by DAB; address data goes through Functions.

### AI additions

| Object | Purpose |
| ------ | ------- |
| `Production.ProductDescription.DescriptionEmbedding` `VECTOR(1536)` | Semantic search over descriptions |
| `Production.ProductReview.CommentsEmbedding` `VECTOR(1536)` | Semantic search over reviews |
| `Production.ProductName.ProductNameEmbedding` `VECTOR(1536)` | Translated product names (one row per product and culture) with embeddings |
| `Production.ProductReviewReply` | AI-generated or staff replies to reviews |
| `Production.ProductReviewVote` | One helpful vote per signed-in shopper and review; written only by the Functions vote route in the same transaction as `ProductReview.HelpfulVotes` |
| `Production.vProductSearch`, `Production.vHelpMeChoose`, `Production.vProductAndDescription` | Views used by search and Help Me Choose |

Embeddings are seeded from CSV files and searched with `VECTOR_DISTANCE('cosine', …)`.
See [AI architecture](ai-architecture.md#embeddings-and-vector-search).

### Eventing objects

| Object | Used by |
| ------ | ------- |
| Change Event Streaming group `RealtimeNotifications` (29 tables, including `Sales.SalesOrderHeader`) and scoped credential `SqlChangesEventHubCredential` | Streams committed DML to the `sql-changes` Event Hub for the `DatabaseChanges` Event Hubs trigger, which also starts post-checkout processing for new orders |

How these produce live updates is in [real-time eventing](realtime-eventing.md).

### Event Hubs

An Event Hubs Standard namespace (`av-evh-*`, [`eventhubs.bicep`](../../infra/modules/eventhubs.bicep))
holds the `sql-changes` hub (2 partitions, 1-day retention) and the `functions` consumer
group. Local (SAS) authentication is disabled; the runtime identity sends (as the SQL
server's identity) and receives with Event Hubs data roles scoped to the hub. The namespace
uses its public endpoint because Change Event Streaming requires it. Events carry change
signals only; `DatabaseChanges` reads the table and operation, plus the order ID, customer ID
and online flag of new `SalesOrderHeader` rows, and discards other row values.

### Database access

- The **seed managed identity** is the server's Entra admin. The seed job uses it to build
  the schema and grant the **runtime managed identity** its database permissions by SID:
  `db_datareader`, `db_datawriter`, `EXECUTE`, XML schema
  collection access and `VIEW DEFINITION`.
- DAB, Functions and api-mcp connect as the runtime identity with
  `Authentication=Active Directory Default`.
- Public network access is disabled, so a developer machine cannot connect directly.
  Use DAB or Functions through `scripts/utilities/azure-auth.py`. See [networking](networking.md).

## Azure Storage

One StorageV2 account (LRS, Cool access tier) with shared-key access and public network
access disabled. Every queue, table, container and share is declared in
[`infra/modules/storage.bicep`](../../infra/modules/storage.bicep). The
[storage resource reference](../reference/storage-resources.md) lists each one with its
producers and consumers.

```mermaid
flowchart TB
  subgraph queues["Application queues (representative)"]
    qo["Orders: order-receipt-generation, order-email-generation,<br/>sales-order-status, auto-promotion-queue"]
    qai["AI jobs: ai-job-chat-queue, ai-job-image-queue,<br/>ai-job-embeddings-queue, product-thumbnail-generation"]
    qm["Operations: production-wo-queue, supply-chain-orders-queue,<br/>warehouse-ops-queue, manufacturing-agent-queue,<br/>finance-agent-queue, people-agent-queue, business-review-queue"]
    qs["Other: simulation-order-queue, review-moderation-queue,<br/>verified-reviews-queue, utility-status-queue"]
  end
  subgraph tables["Tables (representative)"]
    tsim["shoppingSimulator, awOrderPipelineConfig, awAutoPromotionConfig"]
    tmfg["awManufacturing, awSupplyChain, awWarehouse"]
    tagent["awManufacturingAgentConfig, awManufacturingAgentRuns,<br/>awManufacturingProposals"]
    tfin["awFinanceAgentConfig, awFinanceAgentRuns,<br/>awFinanceProposals"]
    tex["awBusinessReviews, awReviewTasks,<br/>awAgentCollaborationPolicies, awOrganizationalMemoryIndex"]
    trev["verifiedReviewsJob, reviewModerationJob"]
    tai["aiRateLimits"]
    tmcp["awMcpTasks (api-mcp)"]
  end
  subgraph blobs["Blob containers"]
    b1["adventureworks-receipts (private)"]
    b2["locales"]
    b3["function-releases"]
    b4["business-review-checkpoints (private)"]
  end
  subgraph files["File share"]
    f1["seed-job-logs (SMB, 5 GB)"]
  end
```

| Kind | Notes |
| ---- | ----- |
| Queues | Functions host settings: batch size 16, max dequeue count 5 (then the `-poison` queue), visibility timeout 30 minutes |
| Tables | Simulator, operational agent and review workflow state live here. SQL stores the business records, including the finance cash ledger and timecards. `awMcpTasks` stores MCP Tasks for api-mcp. The organizational memory table indexes approved lessons held in Foundry. |
| Blobs | Receipts and review checkpoints use separate private containers. `locales` holds translated language files. `function-releases` holds Flex Consumption deployment packages. The Functions host also uses `azure-webjobs-hosts` and `azure-webjobs-secrets`. |
| File share | `seed-job-logs` is mounted into the seed job at `/logs` with managed-identity SMB access (no account key). `GET /api/seed/status` reads it |

### Durable Functions task hub

Durable orchestrations use the task hub `AdventureWorksFunctions` in the same storage
account: control queues `control-00` to `control-03`, a `workitems` queue, `History`,
`Instances` and `Partitions` tables, and lease and large-message blob containers. New
utility orchestrations run as version `push-v1`.

## Provisioning rules

- **Infrastructure as code only.** Queues, tables, blob containers and the file share
  come from `storage.bicep`; SQL objects come from the seed job. Application code never
  calls `CreateIfNotExistsAsync`, `CreateIfNotExists` or `CreateTableIfNotExistsAsync`.
- **New queue or table?** Add queues to `applicationQueueDescriptions` (the module creates
  the matching poison queue) or tables to `tableServices.tables`, then update the matching
  `DependencyHealthService.Application*` list.
- **Tests** may create a temporary, randomly named table and delete it in cleanup; they
  must not touch application tables or add test tables to IaC.

## Health checks

At startup Functions checks every listed application resource and logs a warning for
anything missing; it does not create resources or fail startup. Queues and blob containers
are checked with `GetPropertiesAsync`; tables with a one-row `QueryAsync`. The same checks
back `GET /api/health/readiness`. See
[HEALTH_DIAGNOSTICS.md](../features/monitoring/HEALTH_DIAGNOSTICS.md).

## Related documentation

- [Storage resource reference](../reference/storage-resources.md)
- [DAB entity reference](../reference/dab-entities.md)
- [Real-time eventing](realtime-eventing.md)
- [Seed job](../services/seed-job.md)
- [Networking](networking.md)
