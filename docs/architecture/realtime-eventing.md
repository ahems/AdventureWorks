---
title: Real-time updates with Azure Web PubSub (no polling)
summary: How AdventureWorks pushes live data changes from Azure Functions and SQL to the storefront, admin and manufacturing apps through Azure Web PubSub groups, and how each app turns events into cache refreshes without polling.
audience: [developer, security-reviewer, ai-agent]
components: [api-functions, app, app-admin, app-manufacturing, seed-job, infra]
related: [../reference/webpubsub-events.md, system-overview.md, data-stores.md, identity-and-auth.md, ../../api-functions/README.md]
---

# Real-time updates with Azure Web PubSub (no polling)

When data changes — an order is placed, a work order completes, a review is moderated —
the server tells every interested browser straight away. The browsers then re-read only
the data that changed. No page polls on a timer and no page has a manual refresh button
for live data.

The push channel is **Azure Web PubSub** (Free tier, hub `adventureworks`). Azure
Functions is the only publisher. The storefront, Business Management Portal and Manufacturing Portal
are subscribers. The complete list of event names and payloads is in the
[Web PubSub event reference](../reference/webpubsub-events.md).

## How it fits together

```mermaid
flowchart LR
  subgraph producers["Producers (Azure Functions)"]
    explicit["Explicit sends<br/>SendToGroupAsync"]
    notify["NotifyingTableClient<br/>state-changed"]
    ces["DatabaseChanges Event Hubs trigger<br/>database-changed<br/>+ new-order processing"]
    util["Utility lifecycle observer<br/>utility-status-changed"]
  end

  wps["Azure Web PubSub<br/>hub: adventureworks"]

  subgraph groups["Groups"]
    g1["orders"]
    g2["manufacturing-ops · manufacturing-agent"]
    g3["warehouse · supply-chain · finance"]
    g4["shopping-simulator · reviews · promotions · utilities"]
    g5["people · people-agent"]
    g6["business-reviews"]
  end

  subgraph consumers["Consumers"]
    sf["Storefront<br/>orders → cart + order history refresh"]
    ad["Business Management Portal<br/>250 ms batch"]
    mf["Manufacturing Portal<br/>2 s batch"]
  end

  explicit --> wps
  notify --> wps
  ces --> wps
  util --> wps
  wps --> g1 & g2 & g3 & g4 & g5 & g6
  g1 --> sf
  g1 --> ad
  g1 --> mf
  g2 --> mf
  g3 --> mf
  g2 --> ad
  g3 --> ad
  g4 -.->|"shopping-simulator"| mf
  g4 --> ad
  g5 --> ad
  g6 --> ad & mf
```

## Connecting: the negotiate endpoint

A browser never chooses its own groups. It asks Functions for a connection URL and the
server decides which groups the signed-in user may join.

```mermaid
sequenceDiagram
  autonumber
  participant B as Browser app
  participant FN as Functions /api/webpubsub/negotiate
  participant WPS as Azure Web PubSub

  B->>FN: GET (Functions-audience token)
  Note over FN: Needs realtime.connect.<br/>Pick groups whose scope the token holds<br/>and, for internal groups, a non-consumer category
  FN->>WPS: Generate client URL (managed identity)<br/>with joinLeaveGroup grants, valid 1 hour
  FN-->>B: { url }
  B->>WPS: WebSocket connect, join granted groups
  WPS-->>B: Events for those groups
```

| Response | Meaning |
| -------- | ------- |
| `200 { url }` | Connected; join the granted groups |
| `401 authentication_required` | No valid Functions token |
| `403 insufficient_scope` | Token lacks `realtime.connect` |
| `403 no_authorized_groups` | Token has `realtime.connect` but no group's business scope |
| `503` | Web PubSub is not configured |

### Groups and who may join

| Group | Business scope required (any of) | Internal category required | Joined by |
| ----- | -------------------------------- | -------------------------- | --------- |
| `orders` | `orders.read`, `manufacturing.read` | No | Storefront, admin, manufacturing |
| `manufacturing-ops` | `manufacturing.read` | Yes | Admin (Monitoring page), manufacturing |
| `manufacturing-agent` | `manufacturing.read` | Yes | Admin (Monitoring page), manufacturing |
| `warehouse` | `inventory.read`, `manufacturing.read` | Yes | Admin, manufacturing |
| `supply-chain` | `inventory.read`, `manufacturing.read` | Yes | Admin (Monitoring page), manufacturing |
| `finance` | `finance.read` | Yes | Admin |
| `finance-agent` | `finance.read` | Yes | Admin |
| `people` | `people.read` | Yes | Business Management Portal |
| `people-agent` | `people.read` | Yes | Business Management Portal |
| `business-reviews` | `collaboration.read` | Yes | Business Management Portal, Manufacturing Portal |
| `shopping-simulator` | `admin.read`, `manufacturing.read` | Yes | Admin, manufacturing |
| `reviews` | `admin.read` | Yes | Admin |
| `promotions` | `admin.read` | Yes | Admin |
| `utilities` | `admin.read` | Yes | Admin |

A consumer token can only join `orders`. Because grants follow scopes, an admin role
without a group's scope (for example a sales admin without `inventory.read`) does not
receive that group's events.

## Producers

All sends are fire-and-forget: a failed publish is logged and never fails the business
operation.

### 1. Explicit domain events

Services call `WebPubSubService.SendToGroupAsync(group, payload)` after a mutation, for
example `manufacturing-ops: wo-completed` or `orders: order-status-changed`. High-rate
events use `SendCoalescedAsync`: the first event is sent immediately and further events
for the same key within a **5-second window** are merged into one trailing send.

### 2. Table Storage state changes

Simulation and configuration state lives in Azure Table Storage. Services wrap their
tables in `NotifyingTableClient`, which sends a coalesced `state-changed` event after
every successful write:

| Table(s) | Group |
| -------- | ----- |
| `shoppingSimulator` | `shopping-simulator` |
| `awManufacturingAgentConfig`, `awManufacturingAgentRuns`, `awManufacturingProposals` | `manufacturing-agent` |
| `awFinanceAgentConfig`, `awFinanceAgentRuns`, `awFinanceProposals` | `finance-agent` |
| `awWarehouse` | `warehouse` |
| `awSupplyChain` | `supply-chain` |
| `awOrderPipelineConfig` | `orders` |
| `awManufacturing` | `manufacturing-ops` |
| `awAutoPromotionConfig` | `promotions` |

### 3. SQL changes through Change Event Streaming

DAB writes straight to SQL, so Functions code never sees those changes. To catch them,
the seed job enables **Azure SQL Change Event Streaming** (CES, public preview) and adds
29 tables to the `RealtimeNotifications` stream group
([`change-event-streaming.sql`](../../seed-job/sql/change-event-streaming.sql)). CES reads
committed DML from the transaction log and sends one CloudEvent per row change to the
`sql-changes` Event Hub, authenticating as the SQL server's managed identity (the runtime
user-assigned identity, which holds Event Hubs Data Sender on that hub). One Functions
Event Hubs trigger, `DatabaseChanges`, reads batches from the `functions` consumer group
and publishes a coalesced `database-changed` event (`{entity, changeTypes}`) to the
mapped groups.

`DatabaseChanges` reads only the table name and operation (`INS`/`UPD`/`DEL`) from each
event, except for `Sales.SalesOrderHeader` inserts, where it also reads the order ID,
customer ID and online flag to start post-checkout processing (see below). Row values
never leave the function. The parser accepts first-segment indices
of both `0` (documentation examples) and `1` (observed live service). Segments above
`1` and malformed events are skipped; unmapped tables are logged and skipped.
The explicit `Azure.Messaging.EventHubs` dependency is pinned to 5.12.2 because
earlier versions fail when the Functions binding supplies an AMQP enqueue timestamp
as `DateTime` rather than `DateTimeOffset`.

```mermaid
sequenceDiagram
  autonumber
  participant W as Writer (DAB, Functions or seed)
  participant T as Table (e.g. Production.WorkOrder)
  participant CES as Change Event Streaming
  participant EH as Event Hub sql-changes
  participant DC as DatabaseChanges (Functions Event Hubs trigger)
  participant WPS as Web PubSub

  W->>T: INSERT / UPDATE / DELETE (commit)
  T-->>CES: Committed change read from the transaction log
  CES->>EH: CloudEvent com.microsoft.SQL.CES.DML.V1 (managed identity)
  EH-->>DC: Event batch (consumer group functions)
  DC->>DC: Map table → groups, coalesce for 5 s
  DC->>WPS: database-changed → manufacturing-ops, warehouse, …
```

| Entity | Groups |
| ------ | ------ |
| `SalesOrderHeader`, `ShoppingCartItem`, `SalesOrderDetail` | orders |
| `WorkOrder`, `WorkOrderRouting`, `BillOfMaterials`, `ProductModel` | manufacturing-ops |
| `ProductInventory`, `Product` | manufacturing-ops, warehouse, supply-chain |
| `Location` | manufacturing-ops, warehouse |
| `ProductCostHistory`, `ProductListPriceHistory` | manufacturing-ops, finance |
| `TransactionHistory`, `TransactionHistoryArchive` | manufacturing-ops, warehouse, finance |
| `Vendor` | supply-chain, warehouse |
| `ProductVendor` | supply-chain, manufacturing-ops |
| `PurchaseOrderHeader` | supply-chain, warehouse, finance |
| `PurchaseOrderDetail` | supply-chain, warehouse |
| `ProductReview`, `ProductReviewReply` | reviews |
| `SpecialOffer`, `SpecialOfferProduct` | promotions |
| `CurrencyRate` | finance |
| `Finance.Account` | finance |

`Sales.SalesOrderHeader` is also streamed to `orders`. For each **insert**, `DatabaseChanges`
hands the order to `OrderPlacedProcessor`, which drives the order pipeline: receipt job,
first status message, manufacturing-agent run, `order-placed` signal and auto-promotion
counter (see [request flows](request-flows.md#3-checkout-and-the-order-pipeline)). Event Hubs
delivery is at-least-once, so each step is recorded in the `awOrderPlacements` table and
runs once per order, even if an event is redelivered or a batch is retried. A failed step
makes the function throw after invalidations are sent; the `ExponentialBackoffRetry`
policy (5 retries, 5 s to 2 min) reruns the batch and the ledger skips steps that are
already done. After the retries are used up, the checkpoint advances and the failure
stays in the logs. Orders that existed before CES was enabled (the seeded history) are
never processed.

No function uses a Flex Consumption always-ready instance: the Event Hubs trigger scales
from zero with target-based scaling, so a new order after an idle period waits for a cold
start. This lets Functions scale to zero and the serverless database auto-pause. CES
is provisioned by the seed job, not at runtime.

CES limitations to keep in mind:

- It is a preview feature.
- Delivery is near-real-time and asynchronous, not part of the writer's transaction.
  Because CES is log-based, only committed changes are emitted.
- `TRUNCATE TABLE` is not allowed on streamed tables.
- Existing rows are not snapshotted; only changes after enrolment are streamed.
- Columns of unsupported types (for example `geography` or `xml`) are left out of the
  payload. This does not matter here: only the table, operation and order key columns are used.
- A stalled stream (for example an unreachable Event Hub) can block transaction log
  truncation.

### 4. Durable utility jobs

Long-running utilities (`TranslateLanguageFile`, `GenerateProductNameEmbeddings`) run as
Durable Functions orchestrations versioned `push-v1`. They register with a lifecycle
activity, and an observer on `utility-status-queue` checks the orchestration server-side
every 3 seconds and sends `utilities: utility-status-changed`
(`{instanceId, jobType, changeType}`). The browser never receives Durable management URLs.
`host.json` sets `defaultVersion: push-v1` and `versionMatchStrategy: CurrentOrOlder`.

### Payload sanitizing

Before sending to `orders`, `finance`, `people`, `people-agent` or `business-reviews`,
`SanitizePayloadForGroup` replaces the payload with a generic invalidation signal
such as `{"event":"business-reviews-changed"}`. The subsequent API read applies the
caller's permissions and ownership checks. No event carries tokens, private records
or Durable management URLs.

## Consumers

Each app mounts a `useRealTimeUpdates` dispatcher at its root, built on a shared
`useWebPubSub` connection hook.

| App | Groups | Behaviour |
| --- | ------ | --------- |
| Storefront | `orders` | Any event (and every connect) triggers one batched invalidation of the `["shoppingCart"]` and `["orders"]` (prefix, covers order history) queries after 250 ms. The socket re-negotiates after storefront sign-in and sign-out so the server re-selects groups for the new token |
| Business Management Portal | `orders`, `warehouse`, `shopping-simulator`, `reviews`, `promotions`, `utilities`, `finance`, `finance-agent`, `manufacturing-agent`, `manufacturing-ops`, `supply-chain`, `people`, `people-agent`, `business-reviews` | Invalidates the mapped React Query keys and dispatches a `webpubsub` DOM event; status pages use `useLiveUpdates` |
| Manufacturing Portal | `manufacturing-agent`, `manufacturing-ops`, `warehouse`, `supply-chain`, `orders`, `shopping-simulator`, `business-reviews` | Collects events for a fixed 2-second window, then invalidates the mapped query keys once |

### Batching rules

- **Fixed-window batching, not trailing debounce.** The first event opens a window
  (250 ms in admin and storefront, 2 s in manufacturing); everything that arrives inside
  it causes one refresh when it closes. A steady stream cannot postpone refreshes forever.
- **One read in flight.** If an event arrives while a refresh is running, a single
  follow-up refresh is queued.
- **Listener before first read.** Admin `useLiveUpdates` subscribes before its initial
  read so no event is missed during load.
- **Recovery.** On connect and reconnect, apps invalidate the caches they own
  (admin also dispatches `webpubsub-reconnected`). When a hidden tab becomes visible
  again, status reads recover, and React Query's normal window-focus refetch acts as a
  fallback.
- **Admin utilities** filter `utility-status-changed` by `instanceId` and report
  completion once per job.

### When live updates are unavailable

If negotiation or the WebSocket fails, every app shows a "live updates unavailable"
notice. The storefront does not show it to signed-out shoppers, who have no realtime
access by design (status `anonymous`), or while connecting. The app does **not** fall
back to polling; data refreshes the next time the user navigates or focuses the window.

## Limits

The Free tier allows **20 concurrent connections** and **20,000 messages per day**
across all three apps. Coalescing keeps message counts down, but long, high-rate
simulations can still reach the daily limit.

## Adding a new live query

1. **Publish.** In the Functions mutation path, call
   `WebPubSubService.SendToGroupAsync` (or `SendCoalescedAsync`) for the right group. For
   a Table Storage table use `NotifyingTableClient`; for a new SQL table add it to the table list in
   `seed-job/sql/change-event-streaming.sql` and to the `Groups` map in
   `DatabaseChangeNotifications.cs`.
2. **Subscribe.** Register the query key under that group in
   `app/src/hooks/useRealTimeUpdates.ts` or
   `app-manufacturing/src/hooks/useRealTimeUpdates.ts`. In the Business Management Portal, add the key
   to the dispatcher or handle the `webpubsub` DOM event with `useLiveUpdates`.
3. **Do not poll.** Never add `refetchInterval` or a manual refresh button. Run the
   regression test:

   ```bash
   node --experimental-vm-modules --test tests/scripts/test-live-updates.mjs
   ```

   It checks batching, in-flight follow-ups, reconnect and focus recovery, cleanup, and
   fails if recurring network polling appears in any of the three frontends.

## Related documentation

- [Web PubSub event reference](../reference/webpubsub-events.md)
- [Data stores](data-stores.md) — Change Event Streaming and Event Hubs
- [Identity and authentication](identity-and-auth.md) — scopes behind group grants
- [Storefront](../apps/storefront.md), [Business Management Portal](../apps/admin-portal.md),
  [Manufacturing portal](../apps/manufacturing-portal.md)
