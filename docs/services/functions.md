---
title: Azure Functions app (Flex Consumption)
summary: How the .NET 10 isolated Functions app is hosted, configured, secured and run, including its trigger mix, Durable settings, middleware, health endpoints, deployment and tests.
audience: [developer, operator, architect, ai-agent]
components: [api-functions, infra]
related:
  - docs/reference/functions-routes.md
  - docs/features/functions-oauth/ROUTE_SCOPE_MATRIX.md
  - docs/features/functions-oauth/README.md
  - docs/architecture/realtime-eventing.md
  - docs/reference/storage-resources.md
---

# Azure Functions app on Flex Consumption

The `api-functions` service holds the business logic that does not fit plain table CRUD: checkout, order processing, carts, passwords, email, AI content, search, simulations, manufacturing, warehouse, supply chain and real-time push. It is a .NET 10 isolated-worker app in [`api-functions/`](../../api-functions/).

## What it contains

The app contains these trigger types:

| Trigger | Examples |
|---|---|
| HTTP | `PlaceCheckoutOrder`, `SemanticSearch`, `ManufacturingBegin` |
| Queue | `ProcessSalesOrderStatus_QueueTrigger`, `ManufacturingAgentQueue_QueueTrigger`, `WorkOrderOperationProcessor` |
| Timer | See below |
| Event Hubs trigger | `DatabaseChanges` on the `sql-changes` hub (Azure SQL Change Event Streaming); also starts new-order processing |
| Durable orchestrator | `TranslateLanguageFile_Orchestrator`, `GenerateProductNameEmbeddings_Orchestrator` |
| Durable activity | `TranslateSectionActivity`, `SaveNameEmbeddingsActivity` |

Every function, with its route, authorization tier, scope and Web PubSub event, is listed in the [Functions routes reference](../reference/functions-routes.md). Queues and tables are in [storage resources](../reference/storage-resources.md).

### Timers

| Function | Schedule (UTC) | Does |
|---|---|---|
| `ShoppingSimulator_Timer` | every minute | Runs simulator ticks and stops the simulator after its configured duration |
| `SimulationMaintenance_Timer` | every minute and on host start | Auto-shutoff, proposal expiry and scheduled maintenance |
| `ExpireAbandonedReviewJobs` | every minute | Marks abandoned review generation jobs as expired |
| `PeopleTimekeeping_Timer` | daily at 02:00 | Creates timecards and checks for exceptions |
| `BusinessReviewMaintenance` | every two minutes | Expires reviews, requeues due work and removes expired or retired lessons |

Guest-cart cleanup runs in bounded batches during guest-session creation. Delivery promotion
and transaction-history archival are user-initiated through their explicit `POST` routes;
neither runs on a timer while the demo is idle.

### Durable Functions

[`host.json`](../../api-functions/host.json) sets the Durable task hub to `AdventureWorksFunctions`, `defaultVersion` to `push-v1` and `versionMatchStrategy` to `CurrentOrOlder`, so new instances run the current version and older histories still replay.

- `TranslateLanguageFile_HttpStart` and `GenerateProductNameEmbeddings_HttpStart` start orchestrations that report progress through the `utilities` Web PubSub group.
- Bulk product, review and description jobs (`GenerateProductEmbeddings_HttpStart`, `GenerateProductReviewEmbeddings_HttpStart`, `TranslateProductDescriptions_HttpStart`) are not Durable; they enqueue work on the AI job queues.

Orchestration progress is pushed, not polled. See [real-time eventing](../architecture/realtime-eventing.md).

### Queue settings

`host.json` sets `batchSize` 16, `maxDequeueCount` 5 and `visibilityTimeout` 30 minutes. After five failed attempts a message moves to the queue's `-poison` queue.

Queue triggers decode one Base64 layer. A sender whose `QueueClient` uses `QueueMessageEncoding.Base64` (such as the order trigger's auto-promotion client) must pass raw JSON; a client with the default encoding must Base64-encode the JSON itself. Encoding twice makes the message undeserializable.

## Hosting

| Setting | Value |
|---|---|
| Resource | Function App `av-func-*` ([`flex-api-functions.bicep`](../../infra/modules/flex-api-functions.bicep)) |
| Plan | Flex Consumption (FC1), Linux, .NET 10 isolated |
| Scale | Up to 5 instances, 2,048 MB each |
| Always ready | None. `DatabaseChanges`, which also processes new orders, scales from zero with Event Hubs target-based scaling, so Functions and the serverless database can go idle |
| Network | VNet integration to reach private SQL and storage |
| Identity | Runtime user-assigned managed identity for SQL, storage, Event Hubs, Web PubSub, email and Foundry |
| Deployment | `azd deploy api-functions --no-prompt` publishes the project directly (`host: function`); there is no container image |

[`api-functions-postdeploy.sh`](../../scripts/hooks/api-functions-postdeploy.sh), called by the root `postdeploy.sh`, writes prompt-agent IDs, `MCP_SERVICE_URL` and hosted-agent endpoints to the app settings.

## Request pipeline and authorization

Every HTTP trigger uses `AuthorizationLevel.Anonymous`. Authorization happens in worker middleware registered in [`Program.cs`](../../api-functions/Program.cs):

```mermaid
flowchart LR
    A["HTTP request"] --> B["InvocationTraceMiddleware"]
    B --> C["FunctionsAuthorizationMiddleware"]
    C -->|"Public route"| F["Function"]
    C -->|"Valid token, scope and category"| F
    C -->|"Missing or invalid token"| E1["401 + WWW-Authenticate"]
    C -->|"Missing scope or wrong category"| E2["403"]
```

- [`FunctionAuthorizationRegistry.cs`](../../api-functions/Auth/FunctionAuthorizationRegistry.cs) classifies HTTP functions as **Public**, **Authenticated** (Web PubSub negotiation), **Consumer** (ownership applies) or **Internal** (staff scopes apply). In enforced mode an unclassified function is denied. `FunctionAuthorizationRegistryTests` checks that every HTTP function is classified.
- `FUNCTIONS_OAUTH_MODE` selects `disabled` (the code default), `audit` (log decisions, do not block) or `enforced`. Bicep sets `enforced`.
- Tokens are api-mcp JWTs with audience `<issuer>/functions` (`FUNCTIONS_JWT_ISSUER`, `FUNCTIONS_JWT_AUDIENCE`). The OpenID metadata address defaults to `<issuer>/.well-known/openid-configuration`.
- Internal routes require an internal user category plus the route's scope; consumer routes check ownership against the token's `business_entity_id` or `customer_id`.

See the [route scope matrix](../features/functions-oauth/ROUTE_SCOPE_MATRIX.md) and [Functions OAuth](../features/functions-oauth/README.md).

### Calling a route

```bash
python3 scripts/utilities/azure-auth.py request \
  --identity manufacturing --resource functions --path /api/manufacturing/status
```

Use `--identity admin` for orders, customers and reporting routes. See [authenticated local scripts](../testing/AZURE_AUTHENTICATED_SCRIPTS.md).

### GET routes are read-only

HTTP `GET` routes never change state. On-demand jobs use `POST`: `POST /api/orders/delivery/trigger` (promote shipped orders to delivered), `POST /api/archive/trigger` (transaction history archive), `POST /api/TranslateLanguageFile_Terminate?instanceId=…`, and explicit simulator initialization routes such as `POST /api/warehouse/initialize` and `POST /api/manufacturing/workforce/initialize`.

Functions owns the [business review](../features/executive/business-reviews.md) workflow,
including approval, private checkpoints, aggregate SQL reads and dispatch. It calls
the hosted Executive Advisor over Responses and a separate read-only specialist over
native A2A; the operational Manufacturing, Finance and People agents are not review targets.

SQL-backed simulators initialize on explicit user operations rather than from a timer:
warehouse and supply-chain writes can initialize their state, workforce has an explicit
`POST /api/manufacturing/workforce/initialize`, and the finance ledger is created by the
seed job, not at runtime. Their `GET` routes remain read-only. The remaining `SimulationMaintenance_Timer`
work is table-backed agent auto-shutoff and proposal expiry; it does not initialize SQL
simulators or prune SQL-backed data. The offline auth gate requires every protected `GET`
to be listed in `safeFunctionReadRoutes` in [`tests/auth/contracts.json`](../../tests/auth/contracts.json).

## Real-time push

`WebPubSubService` sends events to Web PubSub groups after mutations. Services that store state in Azure Tables use `NotifyingTableClient`, which sends a coalesced `state-changed` event after each write. Azure SQL Change Event Streaming sends direct DAB changes to the `sql-changes` Event Hub, and the `DatabaseChanges` Event Hubs trigger turns them into `database-changed` events. `GET /api/webpubsub/negotiate` returns a client URL for the groups the caller's scopes allow.

See [Web PubSub events](../reference/webpubsub-events.md) and [real-time eventing](../architecture/realtime-eventing.md).

## Code structure and dependency injection

- `Functions/` holds the trigger classes, `Services/` the business logic, `Models/` the DTOs and `Auth/` the authorization middleware and registry.
- `Program.cs` registers services. Services that need SQL read `SQL_CONNECTION_STRING`, which uses `Authentication=Active Directory Default` (the runtime managed identity in Azure):

```csharp
builder.Services.AddScoped<AddressService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new AddressService(connectionString);
});
```

- Storage queues, tables and containers are created by Bicep, never by code. Do not call `CreateIfNotExists*`. To add one, follow [storage resources](../reference/storage-resources.md#adding-a-storage-resource).

Key settings are listed in [environment variables](../reference/environment-variables.md#azure-functions-api-functions).

## Health, OpenAPI and status endpoints

| Route | Purpose |
|---|---|
| `GET /api/health` | Liveness |
| `GET /api/health/readiness` | Checks SQL and the expected queues, tables and containers; returns a sanitized result |
| `GET /api/seed/status` | Reads seed-job progress from the seed log share |
| `GET /api/openapi.json`, `GET /api/swagger/ui` | Hand-maintained OpenAPI document covering a subset of routes; use the routes reference for the full list |
| `GET /api/sitemap.xml` | XML sitemap of catalog pages |

On startup, `Program.cs` also checks that every expected storage resource exists and logs a warning for any that is missing. See [health diagnostics](../features/monitoring/HEALTH_DIAGNOSTICS.md).

## Telemetry

- **Trace correlation.** [`InvocationTraceMiddleware`](../../api-functions/Functions/InvocationTraceMiddleware.cs) runs first for every invocation. It makes the worker's trace match the host request's W3C trace, so custom events, SQL dependencies and outbound calls share the request's `operation_Id`.
- **Sampling.** `host.json` never samples requests, events or exceptions. The worker re-adds adaptive sampling at 20 items per second and never samples events or exceptions.
- **SQL identity evidence.** The shared [`SqlPrincipalTelemetry`](../../api-mcp/AdventureWorks/Telemetry/SqlPrincipalTelemetry.cs) service (compiled from api-mcp) emits `Sql.SessionPrincipal` with scope `function:<name>`. The event compares the principal behind `SQL_CONNECTION_STRING` with `AZURE_CLIENT_ID`, using hashes only.
- **Foundry errors.** Failed Responses API calls log the error code and type, rate-limit headers and request sizes, never the response body.

Custom events and queries are listed in [monitoring](../operations/monitoring.md).

## Deploying and testing changes

The Functions app runs only in Azure; its SQL database and storage account are private. Deploy changes with `azd deploy api-functions --no-prompt`, then call the deployed routes with the [authenticated helper](../testing/AZURE_AUTHENTICATED_SCRIPTS.md). The offline auth gate (`validate-auth.sh --offline`) starts its own Functions host and Azurite only to test the middleware.

## Tests

`api-functions.Tests/` contains the unit tests, including the authorization registry tests:

```bash
dotnet test api-functions.Tests
```

See the [testing strategy](../testing/testing-strategy.md).
