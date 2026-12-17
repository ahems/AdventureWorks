---
title: Promotions, special offers and AI auto-promotions
summary: How admins create and translate special offers with an AI promotion agent, how automatic promotions are generated after a configurable number of orders, and how the storefront shows sale prices.
audience: [developer, demo-presenter, operator]
components: [app, app-admin, api, api-functions, api-mcp]
related:
  - ../commerce/catalog-and-browsing.md
  - ../commerce/order-lifecycle.md
  - ../ai/foundry-agents.md
  - ../i18n/localization.md
  - ../../reference/webpubsub-events.md
---

# Promotions, special offers and AI auto-promotions

Promotions are AdventureWorks special offers (`Sales.SpecialOffer`) linked to products (`Sales.SpecialOfferProduct`). Admins can create them by hand or with an AI promotion agent, and can let the system create promotions automatically as orders come in. The storefront applies active discounts to product prices and lists them on the **Sale** page.

## What it does

- **Sales → Promotions** (`/promotions` in the Business Management Portal): create, edit, delete and assign products to special offers.
- **AI promotion wizard:** describe a promotion type and category; the agent proposes the discount, dates, description and products. Ask follow-up questions to refine it.
- **Translation:** translate a promotion description into the storefront languages.
- **Auto-promotions** (`/auto-promotions`): automatically create a promotion every N consumer or store orders.
- **Clearance promotions** from the admin **Reports** pages for overstocked items.
- **Storefront:** discounted prices on product cards and pages, plus the `/sale` page.

## Try it

- **UI:** under **Sales**, open **Promotions → Generate with AI**, or **Auto-Promotions** to view the thresholds.
- **API** (read-only):

  ```bash
  python3 scripts/utilities/azure-auth.py request \
    --identity admin --resource functions --path /api/auto-promotion/config

  python3 scripts/utilities/azure-auth.py request \
    --identity admin --resource dab --path '/api/SpecialOffer?$first=5'
  ```

## How it works

```mermaid
flowchart TD
  Admin["Admin Promotions page"] -->|"POST /api/GeneratePromotion"| Fn["Azure Functions"]
  Fn -->|"Product, inventory and sales data"| SQLR[("Azure SQL")]
  Fn -->|"Data + request (no tool calls)"| Agent["Promotion agent (Foundry)"]
  Agent -->|"Suggestion"| Admin
  Admin -->|"DAB create/update"| SQL[("Sales.SpecialOffer + SpecialOfferProduct")]
  Order["New order (DatabaseChanges via SQL CES)"] --> Count{"Counter reached threshold?"}
  Count -- "Yes" --> Q["Queue auto-promotion-queue"]
  Q --> Auto["AutoPromotionQueueTrigger"]
  Auto --> Agent2["Promotion agent"]
  Auto --> SQL
  Auto --> Expire["Expire offers with out-of-stock products"]
  Auto --> Push["Web PubSub promotions: auto-promotion-created"]
  SQL --> Store["Storefront prices and /sale"]
```

### AI-generated promotions

`POST /api/GeneratePromotion` with `{ promotionType, offerCategory?, categoryId?, categoryName?, subcategoryId?, subcategoryName?, previousThreadId? }` loads live price, cost, inventory and recent-sales data for the target products (the same query as the MCP `get_products_for_promotion` tool) and sends it to the promotion agent, which returns a suggested promotion without calling tools. Pass the returned conversation ID back as `previousThreadId` to refine it ("make it 20%"). The admin then saves it with DAB. `POST /api/TranslatePromotion` translates the description.

The server validates the suggested campaign dates before they are returned or saved: the start must be within 14 days of today and the end 1–56 days after the start. A date that is off by exactly one year (for example, a campaign crossing New Year that uses the current year for its end date) is corrected; any other invalid date falls back to starting today or a 14-day campaign. Corrections are explained in the suggestion's `scheduleCorrection` field and in auto-promotion Activity History, and tracked as the `PromotionAgent.ScheduleCorrected` event.

### Auto-promotions

1. `OrderPlacedProcessor`, started by the `DatabaseChanges` trigger for each new order streamed by SQL Change Event Streaming, counts consumer (online) and store orders once per order.
2. When a counter reaches its threshold, a job goes on `auto-promotion-queue`.
3. `AutoPromotionQueueTrigger` asks the promotion agent for a promotion across all products:
   - Consumer orders alternate between **Promotional Discount** and **Clearance** (offer category Customer).
   - Store orders create a **Volume Discount** (offer category Reseller).
4. It creates the special offer, assigns the suggested products, expires any offers whose products are out of stock and sends `auto-promotion-created`.
5. If the model is rate limited (Foundry still returns 429, for example when the shared `chat` deployment's token quota is exhausted), the trigger opens a shared pause in `awAutoPromotionConfig` (`model-backoff` row): 60 s doubling to 15 min, or a longer `Retry-After` up to 1 h. Every queued job defers until the pause ends rather than calling the model, keeps its consumer promotion type, and is dropped after 12 rate-limited attempts (the next threshold enqueues a new job). This is the same `ModelCapacityBackoff` used by the [manufacturing agent](../../services/manufacturing-agent.md). Other failures still rely on the queue's retry and poison handling.

| Route | Purpose |
|---|---|
| `GET` / `PUT /api/auto-promotion/config` | `isEnabled`, `triggerOnConsumerOrders`, `triggerOnStoreOrders` and the two thresholds |
| `POST /api/auto-promotion/reset-counters` | Reset the order counters |

Auto-promotions are disabled by default; both thresholds default to 50 orders.

#### Activity History

The Auto-Promotions page shows **five recent activities** and an **Activity History**
dialog. History includes successful and failed attempts, Status and Duration
(Previous hour, the default; Previous day; All) filters that refresh immediately,
a summed estimated list-price cost for the selected range, and newer/older
pagination. Expand an entry for
the full campaign suggestion and AI explanation, product selection reasons,
live price/cost/inventory/sales data supplied to the model, reported model/token
usage, measured durations, SQL creation/product-assignment timeline and expired
promotion IDs. A failed attempt can include already-completed SQL steps; a queue
retry is a separate activity, not a claim that the earlier attempt was rolled back.

The promotion model does **not** call tools in this workflow: the server retrieves
`GetProductsForPromotion` data first and supplies it with tools disabled. History
labels this distinction instead of inventing model tool calls or hidden reasoning.

The existing `admin.read` endpoint supports
`GET auto-promotion/config?history=true&limit=20`, returning `{ items, nextCursor }`.
Optional `cursor`, `status=completed|failed`, `from` (inclusive ISO timestamp) and
`to` (exclusive ISO timestamp) filter the archive. `detail=<activity ID>` returns
the full evidence. The ordinary config response is unchanged.

History is stored in the existing `awAutoPromotionConfig` table using `activities`,
`activity-details` and `activity-manifests` partitions. Detail strings are split
into separate rows to preserve long responses. Records survive counter resets
until the backing environment is deleted; no new provisioning is required. Activities
before this feature was installed cannot be reconstructed. Updates are pushed
through the existing `promotions` Web PubSub group, without polling.

### MCP tools

| Tool | Scope | Use |
|---|---|---|
| `get_active_promotions` | `products.read` | Agents apply current discounts when planning orders |
| `get_products_for_promotion` | `admin.read` | Rank products for a promotion type (admin chat) |
| `get_overstock_items` | `manufacturing.read` (internal) | Find overstocked finished goods (clearance candidates) |

## Data & storage

| Data | Store |
|---|---|
| Offers and product links | `Sales.SpecialOffer`, `Sales.SpecialOfferProduct` (localized descriptions per culture) |
| Auto-promotion config and counters | Table `awAutoPromotionConfig` |
| Auto-promotion jobs | Queue `auto-promotion-queue` |

## Events (Web PubSub)

Group `promotions` (internal):

| Event | Meaning |
|---|---|
| `auto-promotion-created` | An automatic promotion was created |
| `database-changed` | `SpecialOffer` or `SpecialOfferProduct` changed |
| `state-changed` | Auto-promotion config or counters changed |

See [Web PubSub events](../../reference/webpubsub-events.md).

## Security

- Anonymous shoppers can read special offers through DAB; only internal roles can change them.
- `GeneratePromotion`, `TranslatePromotion`, `PUT auto-promotion/config` and `reset-counters` require `admin.write`; `GET auto-promotion/config` requires `admin.read`.

## Configuration

| Setting | Purpose |
|---|---|
| `AI_AGENT_PROMOTION_ID` | Promotion agent |
| `AI_AGENT_TRANSLATION_ID` | Promotion translation |

## Limits

- Each AI promotion is a model call; auto-promotions can add AI cost during long [shopping simulator](../simulators/shopping-simulator.md) runs.
- Storefront checkout discount codes (`SAVE10` and others) are separate demo codes stored in `Sales.DiscountCode` and validated by Functions; see [Cart and checkout](../commerce/cart-and-checkout.md).

## Related code & docs

- `api-functions/Functions/GeneratePromotionFunction.cs`, `TranslatePromotionDescriptions.cs`, `AutoPromotionControlFunction.cs`, `AutoPromotionQueueTrigger.cs`
- `api-functions/Services/PromotionAgentService.cs`, `AutoPromotionConfigService.cs`
- `app-admin/src/pages/PromotionsPage.tsx`, `AutoPromotionsPage.tsx`, `app-admin/src/components/GeneratePromotionWizardDialog.tsx`
- `app/src/pages/SalePage.tsx`
- [Foundry agents](../ai/foundry-agents.md) · [Localization](../i18n/localization.md)
