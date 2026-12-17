---
title: Azure Functions route and trigger reference
summary: Catalog of Azure Functions in api-functions, with trigger, HTTP method and route, authorization tier, OAuth scope, Web PubSub push events and behaviour notes, grouped by feature area.
audience: [developer, operator, security-reviewer, ai-agent]
components: [api-functions]
related:
  - docs/services/functions.md
  - docs/features/functions-oauth/ROUTE_SCOPE_MATRIX.md
  - docs/reference/webpubsub-events.md
  - docs/reference/storage-resources.md
---

# Azure Functions route and trigger reference (all 312 functions)

This page lists every function in the `api-functions` Flex Consumption app: what triggers it, the HTTP route or trigger source, the OAuth tier and scope enforced by the Functions middleware, and the Web PubSub events it pushes.

**How this page was derived.** The rows were generated from the current source tree, not written by hand:

- Function names, triggers, HTTP methods, routes, queue names, timer schedules, SQL tables and Event Hubs come from the `[Function]`, `[HttpTrigger]`, `[QueueTrigger]`, `[TimerTrigger]`, `[EventHubTrigger]`, `[OrchestrationTrigger]` and `[ActivityTrigger]` attributes in `api-functions/Functions/*.cs` (queue-name constants resolved to their values).
- Tier, scope and ownership notes come from `api-functions/Auth/FunctionAuthorizationRegistry.cs`.
- The **Web PubSub push** and **Notes** columns were checked by hand against the `WebPubSubService.SendToGroupAsync` / `SendCoalescedAsync` call sites and `NotifyingTableClient` users in `api-functions/Services/`.
- The result was cross-checked against the per-route authorization matrix in [ROUTE_SCOPE_MATRIX.md](../features/functions-oauth/ROUTE_SCOPE_MATRIX.md).

If you add, rename or re-route a function, update this page and the route matrix. The registry itself is checked by `api-functions.Tests/FunctionAuthorizationRegistryTests.cs`, which fails if an HTTP function has no registry entry.

## Totals

| Trigger type | Count |
|---|---|
| HTTP | 279 |
| Durable activity | 6 |
| Queue | 19 |
| Timer | 5 |
| Durable orchestrator | 2 |
| Event Hubs trigger | 1 |
| **Total** | **312** |

| HTTP authorization tier | Count | Meaning |
|---|---|---|
| Public | 20 | No token required: guest cart, sign-up, password reset, semantic search and Help Me Choose, AI chat entry points, health, OpenAPI, sitemap and seed status. Some of these routes apply their own checks when a token is present. |
| Authenticated | 1 | Any valid Functions-audience token (`/api/webpubsub/negotiate`, which also requires `realtime.connect`). |
| Consumer | 20 | Signed-in shopper; the registry adds an ownership check on the customer or business-entity identifier. |
| Internal | 238 | Employee or manufacturing category plus the listed scope. |

| Scope (HTTP functions) | Count |
|---|---|
| `manufacturing.read` | 39 |
| `admin.write` | 40 |
| `manufacturing.write` | 29 |
| `collaboration.read` | 4 |
| `organization.memory.manage` | 1 |
| `admin.read` | 19 |
| `people.read` | 18 |
| `people.write` | 15 |
| `sales.read` | 19 |
| `finance.read` | 15 |
| `finance.write` | 15 |
| `orders.write` | 9 |
| `customers.write` | 9 |
| `orders.read` | 7 |
| `customers.read` | 5 |
| `people.pay.read` | 4 |
| `people.pay.write` | 3 |
| `monitoring.read` | 5 |
| `monitoring.write` | 2 |
| `realtime.connect` | 1 |

Non-HTTP triggers have no tier or scope: they run inside the Functions host with the runtime managed identity. 46 of the internal HTTP routes are also reached by api-mcp tools through its Functions proxy (see [api-mcp](../services/api-mcp.md)).

## Legend

- **Method and route / source**: for HTTP, the method(s) and the full path including the `/api` prefix. Routes shown as `/api/<FunctionName>` use the default route (no `Route` set). For other triggers: queue name, timer CRON (six-field, seconds first, UTC), SQL table, Event Hub, or the Durable function type.
- **Web PubSub push**: `group:event`. On the wire, `orders`, `finance`, `people`, `people-agent` and `business-reviews` carry only generic invalidation events; the original producer event name may be shown for traceability. `*` marks a conditional push. `state-changed` events come from `NotifyingTableClient` and are coalesced in a 5-second window. See [Web PubSub events](webpubsub-events.md).
- **Notes**: ownership checks, default routes and other behaviour worth knowing. Every HTTP `GET` is a pure read; see [GET routes are read-only](../services/functions.md#get-routes-are-read-only).

## Functions by feature area

### Executive and departmental reviews

See the [authorization matrix](../features/functions-oauth/ROUTE_SCOPE_MATRIX.md#business-reviews-5)
for handler-level restrictions. Changes send `business-reviews:business-reviews-changed`
to both internal portals, which then reread their role-scoped view. Functions calls
the Executive Advisor over Responses for planning and synthesis. It dispatches only
approved tasks to the Business Review Specialist's native A2A endpoint.

| Function | Method and route / source | Purpose |
|---|---|---|
| `GetBusinessReviews` | `GET /api/business-reviews` | Role-specific workspace, approved lessons and incoming policies |
| `StartBusinessReview` | `POST /api/business-reviews` | Validate, budget and checkpoint an investigation |
| `DecideBusinessReview` | `POST /api/business-reviews/{id:guid}/decision` | Conditional, revision-bound decisions |
| `SetBusinessReviewPolicy` | `POST /api/business-reviews/policy` | Receiver controls |
| `ManageBusinessReviewMemory` | `POST /api/business-reviews/{id:guid}/memory` | Approve or forget a catalog lesson |
| `BusinessReviewQueue` | `business-review-queue` | Resume authorized workflow and dispatch specialists |
| `BusinessReviewMaintenance` | `0 */2 * * * *` | Expiry, queued work recovery and retired item deletion |

### Orders and checkout

Source files: `CheckoutFunctions.cs`, `OrderDetailFunctions.cs`, `StoreOrderFunctions.cs`, `GenerateOrderWithAIFunction.cs`, `GenerateOrdersBulkFunction.cs`. 13 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `PlaceCheckoutOrder` | HTTP | POST `/api/orders/checkout` | Consumer | `orders.write` | — | Ownership: customerId + businessEntityId (signed consumer); both addresses linked to the person. Server-priced; header and lines in one SQL transaction. The `DatabaseChanges` CES trigger (`OrderPlacedProcessor`) sends the order events. |
| `QuoteCheckout` | HTTP | POST `/api/orders/checkout/quote` | Consumer | `orders.read` | — | Same ownership checks; read-only server price and discount-code check |
| `GetOwnedOrderDetails` | HTTP | GET `/api/orders/details` | Consumer | `orders.read` | — | Ownership: orderIds(owner CustomerID) |
| `GetStores` | HTTP | GET `/api/stores` | Internal | `admin.read` | — | — |
| `GetStoreById` | HTTP | GET `/api/stores/{storeId:int}` | Internal | `admin.read` | — | — |
| `GetStoreOrders` | HTTP | GET `/api/stores/{storeId:int}/orders` | Internal | `admin.read` | — | — |
| `PlaceStoreOrder` | HTTP | POST `/api/store-orders` | Internal | `admin.write` | orders:order-placed | — |
| `GetStoreProducts` | HTTP | GET `/api/store-products` | Internal | `admin.read` | — | — |
| `GetOrderLines` | HTTP | GET `/api/orders/{orderId:int}/lines` | Internal | `admin.read` | — | — |
| `GetProductCatalog` | HTTP | GET `/api/product-catalog` | Internal | `admin.read` | — | — |
| `GetStoreTerritories` | HTTP | GET `/api/store-territories` | Internal | `admin.read` | — | — |
| `GenerateOrderWithAI` | HTTP | POST `/api/GenerateOrderWithAI` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateOrdersBulk` | HTTP | POST `/api/GenerateOrdersBulk` | Internal | `admin.write` | — | Default route (function name) |

### Order pipeline, status processing and delivery

Source files: `ProcessSalesOrderStatus.cs`, `OrderStatusFunctions.cs`, `OrderPipelineControlFunction.cs`, `OrderDeliveryTimerFunction.cs`, `OrderCancelFunctions.cs`. 10 functions. New orders are started by `DatabaseChanges` (below) through `OrderPlacedProcessor`.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `ProcessSalesOrderStatus_QueueTrigger` | Queue | `sales-order-status` | — | — | orders:order-status-changed; finance:transaction (ledger Revenue on ship) | — |
| `BeginProcessingOrder` | HTTP | POST `/api/orders/begin-processing-order` | Internal | `orders.write` | — | — |
| `ShipOrder` | HTTP | POST `/api/orders/{salesOrderId:int}/ship` | Internal | `orders.write` | — | — |
| `CancelOrder` | HTTP | POST `/api/orders/{salesOrderId:int}/cancel` | Internal | `orders.write` | orders:order-status-changed | Only Status 1, 2 or 3; 409 otherwise |
| `OrderPipeline_GetConfig` | HTTP | GET `/api/orders/pipeline/config` | Internal | `orders.read` | — | — |
| `OrderPipeline_PutConfig` | HTTP | PUT `/api/orders/pipeline/config` | Internal | `orders.write` | orders:state-changed (sanitized) | — |
| `OrderPipeline_GetStatus` | HTTP | GET `/api/orders/pipeline/status` | Internal | `orders.read` | — | — |
| `OrderPipeline_PromotePending` | HTTP | POST `/api/orders/pipeline/promote-pending` | Internal | `orders.write` | — | — |
| `OrderPipeline_PromoteApproved` | HTTP | POST `/api/orders/pipeline/promote-approved` | Internal | `orders.write` | — | — |
| `OrderDelivery_HttpTrigger` | HTTP | POST `/api/orders/delivery/trigger` | Internal | `orders.write` | orders:orders-delivered | User-initiated promotion of Status 5→7, sends delivered emails (flag-gated), pushes orders event |

### Carts and cart recovery

Source files: `OwnedCartFunctions.cs`, `CartRecoveryAnalysisFunction.cs`. 5 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GuestCartSession` | HTTP | POST,DELETE `/api/cart/session` | Public | — | — | — |
| `OwnedCartItems` | HTTP | GET,POST,DELETE `/api/cart/items` | Public | — | — | — |
| `OwnedCartItem` | HTTP | PATCH,DELETE `/api/cart/items/{id:int}` | Public | — | — | — |
| `MergeGuestCart` | HTTP | POST `/api/cart/merge` | Consumer | `orders.write` | — | Ownership: consumer + guest session |
| `AnalyzeCartRecovery` | HTTP | POST `/api/carts/analyze-recovery` | Internal | `admin.read` | — | — |

### Customers, addresses, passwords and payment methods

Source files: `AddressFunctions.cs`, `PasswordFunctions.cs`, `PasswordResetFunctions.cs`, `PaymentMethodFunctions.cs`, `GenerateCustomerWithAIFunction.cs`. 16 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GetPersonAddresses` | HTTP | GET `/api/person-addresses` | Consumer | `customers.read` | — | Ownership: businessEntityId |
| `GetAddresses` | HTTP | GET `/api/addresses` | Consumer | `customers.read` | — | Ownership: businessEntityId |
| `GetAddressById` | HTTP | GET `/api/addresses/{id:int}` | Consumer | `customers.read` | — | Ownership: businessEntityId |
| `CreateAddress` | HTTP | POST `/api/addresses` | Consumer | `customers.write` | — | Ownership: businessEntityId |
| `UpdateAddress` | HTTP | PUT `/api/addresses/{id:int}` | Consumer | `customers.write` | — | Ownership: businessEntityId |
| `SetAddressType` | HTTP | PUT `/api/addresses/{id:int}/type` | Consumer | `customers.write` | — | Ownership: businessEntityId |
| `DeleteAddress` | HTTP | DELETE `/api/addresses/{id:int}` | Consumer | `customers.write` | — | Ownership: businessEntityId |
| `Signup` | HTTP | POST `/api/signup` | Public | — | — | — |
| `SetPassword` | HTTP | POST `/api/password` | Consumer | `customers.write` | — | Ownership: businessEntityID(self; internal → customers only) |
| `VerifyPassword` | HTTP | POST `/api/password/verify` | Consumer | `customers.read` | — | Ownership: businessEntityID(self only) |
| `RequestPasswordReset` | HTTP | POST `/api/password/reset/request` | Public | — | — | — |
| `AdminRequestPasswordReset` | HTTP | POST `/api/password/reset/admin-request` | Internal | `customers.write` | — | Staff reset email; reports not-eligible (409) instead of the generic anonymous 202 |
| `ValidateResetToken` | HTTP | POST `/api/password/reset/validate` | Public | — | — | — |
| `ResetPassword` | HTTP | POST `/api/password/reset/complete` | Public | — | — | — |
| `GetPaymentMethods` | HTTP | GET `/api/payment-methods` | Consumer | `customers.read` | — | Ownership: business_entity_id(self) |
| `CreatePaymentMethod` | HTTP | POST `/api/payment-methods` | Consumer | `customers.write` | — | Ownership: business_entity_id(self); masked test cards only |
| `GenerateCustomerWithAI` | HTTP | POST `/api/customers/generate-with-ai` | Internal | `admin.write` | — | — |

### Receipts and email

Source files: `ReceiptCheckFunction.cs`, `GenerateAndSendReceiptFunction.cs`, `GenerateOrderReceipts.cs`, `GenerateMissingReceiptsFunction.cs`, `SendEmailFunction.cs`, `SendPersonEmailFunction.cs`, `GenerateEmailContentFunction.cs`. 10 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `CheckOrderReceipt` | HTTP | GET `/api/orders/{salesOrderId:int}/receipt-status` | Consumer | `orders.read` | — | Ownership: salesOrderId(owner CustomerID) |
| `DownloadOrderReceipt` | HTTP | GET `/api/orders/{salesOrderId:int}/receipt` | Consumer | `orders.read` | — | Ownership: salesOrderId(owner CustomerID) |
| `GenerateAndSendReceipt` | HTTP | POST `/api/orders/generate-and-send-receipt` | Consumer | `orders.read` | — | Ownership: salesOrderId(owner CustomerID) |
| `SendOrderEmail_QueueTrigger` | Queue | `order-email-generation` | — | — | — | — |
| `GenerateOrderReceipts_HttpStart` | HTTP | POST `/api/GenerateOrderReceipts_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateOrderReceipts_QueueTrigger` | Queue | `order-receipt-generation` | — | — | — | — |
| `GenerateMissingReceipts` | HTTP | POST `/api/orders/generate-missing-receipts` | Internal | `admin.write` | — | — |
| `SendCustomerEmail` | HTTP | POST `/api/customers/{customerId:int}/send-email` | Internal | `admin.write` | — | — |
| `SendPersonEmail` | HTTP | POST `/api/persons/{personId:int}/send-email` | Internal | `admin.write` | — | — |
| `GenerateEmailContent` | HTTP | POST `/api/email/generate-ai-content` | Internal | `admin.write` | — | — |

### Product reviews

Source files: `GenerateProductReviewsUsingAI.cs`, `GenerateReviewsWithRepliesFunction.cs`, `GenerateVerifiedReviewsFunction.cs`, `ReviewAnalysisFunction.cs`, `ReviewModerationQueueFunction.cs`, `ReviewJobWatchdog.cs`, `ReviewVoteFunctions.cs`. 14 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GenerateProductReviewsUsingAI_HttpStart` | HTTP | POST `/api/GenerateProductReviewsUsingAI_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateReviewsWithReplies` | HTTP | POST `/api/products/{productId}/generate-reviews-with-replies` | Internal | `admin.write` | — | — |
| `GetVerifiedReviewsSummary` | HTTP | GET `/api/generate-verified-reviews/summary` | Internal | `admin.read` | — | — |
| `StartBatchVerifiedReviews` | HTTP | POST `/api/generate-verified-reviews/start` | Internal | `admin.write` | reviews:generation-state-changed (svc) | Enqueues one `verified-reviews-queue` message per product; may replace a stale job |
| `GetVerifiedReviewsStatus` | HTTP | GET `/api/generate-verified-reviews/status` | Internal | `admin.read` | — | Pure read; reports computed `isStale` (>10 min idle) |
| `GetCustomersWithDeliveredOrders` | HTTP | GET `/api/products/{productId}/customers-with-delivered-orders` | Internal | `admin.read` | — | — |
| `GetProductEligibleReviewerCount` | HTTP | GET `/api/products/{productId}/eligible-reviewer-count` | Internal | `admin.read` | reviews:generation-progress | — |
| `AnalyzeReviewsBatch` | HTTP | POST `/api/reviews/analyze-batch` | Internal | `admin.write` | — | — |
| `ReviewModeration_StartAnalyzeApproveAll` | HTTP | POST `/api/reviews/moderation/start-analyze-approve-all` | Internal | `admin.write` | reviews:moderation-state-changed (svc) | — |
| `ReviewModeration_Status` | HTTP | GET `/api/reviews/moderation/status` | Internal | `admin.read` | — | — |
| `VerifiedReviews_QueueTrigger` | Queue | `verified-reviews-queue` | — | — | reviews:generation-progress; reviews:generation-state-changed (svc) | Idempotent per job and product |
| `ReviewModeration_QueueTrigger` | Queue | `review-moderation-queue` | — | — | reviews:moderation-progress; reviews:moderation-state-changed (svc) | — |
| `ExpireAbandonedReviewJobs` | Timer | `0 * * * * *` | — | — | reviews:<terminal event> (svc) | — |
| `VoteReviewHelpful` | HTTP | POST `/api/reviews/{productReviewId:int}/vote` | Consumer | `customers.write` | reviews:review-votes-changed (only when the count changed) | Voter is the signed business_entity_id; one `Production.ProductReviewVote` row per voter and review; count change in the same SQL transaction; repeat votes return 200 unchanged; own review 403 |
| `RemoveReviewHelpfulVote` | HTTP | DELETE `/api/reviews/{productReviewId:int}/vote` | Consumer | `customers.write` | reviews:review-votes-changed (only when the count changed) | Removes only the signed voter's vote row and decrements the count in the same transaction |

### Search, embeddings and AI job queues

Source files: `SemanticSearchFunction.cs`, `SearchSuggestionsFunction.cs`, `GenerateProductEmbeddings.cs`, `GenerateProductNameEmbeddings.cs`, `GenerateProductReviewEmbeddings.cs`, `AIJobProcessorFunction.cs`. 21 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `SemanticSearch` | HTTP | POST `/api/search/semantic` | Public | — | — | — |
| `GetSearchSuggestions` | HTTP | GET `/api/search/suggestions` | Public | — | — | — |
| `GenerateProductEmbeddings_HttpStart` | HTTP | POST `/api/GenerateProductEmbeddings_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateProductNameEmbeddings_HttpStart` | HTTP | POST `/api/GenerateProductNameEmbeddings` | Internal | `admin.write` | — | — |
| `GenerateProductNameEmbeddings_Orchestrator` | Durable orchestrator | — | — | — | utilities:utility-status-changed via RegisterUtilityLifecycle (push-v1 only) | — |
| `FetchProductNamesActivity` | Durable activity | — | — | — | — | — |
| `GenerateNameEmbeddingsActivity` | Durable activity | — | — | — | — | — |
| `SaveNameEmbeddingsActivity` | Durable activity | — | — | — | — | — |
| `GenerateProductReviewEmbeddings_HttpStart` | HTTP | POST `/api/GenerateProductReviewEmbeddings_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `AIJobProcessor_Image_QueueTrigger` | Queue | `ai-job-image-queue` | — | — | — | — |
| `AIJobProcessor_Embeddings_QueueTrigger` | Queue | `ai-job-embeddings-queue` | — | — | — | — |
| `AIJobProcessor_Chat_QueueTrigger` | Queue | `ai-job-chat-queue` | — | — | — | — |
| `AIJobQueue_Status` | HTTP | GET `/api/ai-job-queue/status` | Internal | `admin.read` | — | — |

### Product content, images, categories and translation

Source files: `GenerateProductContentFunction.cs`, `GenerateProductImages.cs`, `GenerateProductThumbnails.cs`, `TranslateCategoryNames.cs`, `TranslateProductDescriptions.cs`, `TranslateLanguageFile.cs`. 24 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GenerateProductContent` | HTTP | POST `/api/products/generate-content` | Internal | `admin.write` | — | — |
| `GenerateProductImages_HttpStart` | HTTP | POST `/api/GenerateProductImages_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateProductImages_SingleProduct` | HTTP | POST `/api/products/{productId}/generate-images` | Internal | `admin.write` | — | — |
| `GenerateProductThumbnails_QueueTrigger` | Queue | `product-thumbnail-generation` | — | — | — | — |
| `TranslateCategoryName` | HTTP | POST `/api/TranslateCategoryName` | Internal | `admin.write` | — | Default route (function name) |
| `CreateCategory` | HTTP | POST `/api/CreateCategory` | Internal | `admin.write` | — | Default route (function name) |
| `CreateSubcategory` | HTTP | POST `/api/CreateSubcategory` | Internal | `admin.write` | — | Default route (function name) |
| `GetSubcategoryProductCount` | HTTP | POST `/api/GetSubcategoryProductCount` | Internal | `admin.read` | — | Default route (function name) |
| `DeleteCategory` | HTTP | POST `/api/DeleteCategory` | Internal | `admin.write` | — | Default route (function name) |
| `DeleteSubcategory` | HTTP | POST `/api/DeleteSubcategory` | Internal | `admin.write` | — | Default route (function name) |
| `GenerateCategoryWithAI` | HTTP | POST `/api/GenerateCategoryWithAI` | Internal | `admin.write` | — | Default route (function name) |
| `TranslateProductDescriptions_HttpStart` | HTTP | POST `/api/TranslateProductDescriptions_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `TranslateLanguageFile_HttpStart` | HTTP | POST `/api/TranslateLanguageFile_HttpStart` | Internal | `admin.write` | — | Default route (function name) |
| `TranslateLanguageFile_Status` | HTTP | GET `/api/TranslateLanguageFile_Status` | Internal | `admin.read` | — | Default route (function name) |
| `TranslateLanguageFile_Terminate` | HTTP | POST `/api/TranslateLanguageFile_Terminate` | Internal | `admin.write` | — | Terminates a Durable instance (`?instanceId=`); Default route (function name) |
| `TranslateLanguageFile_Orchestrator` | Durable orchestrator | — | — | — | utilities:utility-status-changed via RegisterUtilityLifecycle (push-v1 only) | — |
| `TranslateSectionActivity` | Durable activity | — | — | — | — | — |
| `SaveTranslationResultActivity` | Durable activity | — | — | — | — | — |

### Promotions and auto-promotions

Source files: `GeneratePromotionFunction.cs`, `TranslatePromotionDescriptions.cs`, `AutoPromotionControlFunction.cs`, `AutoPromotionQueueTrigger.cs`. 6 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GeneratePromotion` | HTTP | POST `/api/GeneratePromotion` | Internal | `admin.write` | — | Default route (function name) |
| `TranslatePromotion` | HTTP | POST `/api/TranslatePromotion` | Internal | `admin.write` | — | Default route (function name) |
| `AutoPromotion_GetConfig` | HTTP | GET `/api/auto-promotion/config` | Internal | `admin.read` | — | — |
| `AutoPromotion_UpdateConfig` | HTTP | PUT `/api/auto-promotion/config` | Internal | `admin.write` | promotions:state-changed (table) | — |
| `AutoPromotion_ResetCounters` | HTTP | POST `/api/auto-promotion/reset-counters` | Internal | `admin.write` | promotions:state-changed (table) | — |
| `AutoPromotion_QueueTrigger` | Queue | `auto-promotion-queue` | — | — | promotions:auto-promotion-created | — |

### Exchange rates

Source files: `UpdateExchangeRatesFunction.cs`. 1 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `RefreshExchangeRates` | HTTP | POST `/api/exchange-rates/refresh` | Internal | `admin.write` | — | — |

### Reporting and analytics

Source files: `ReportingFunctions.cs`, `FinancialReportingFunction.cs`, `CustomerStatsFunction.cs`, `GetTopSpendersFunction.cs`. 22 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `ReportRevenueByCategoryReport` | HTTP | GET `/api/reporting/revenue-by-category` | Internal | `sales.read` | — | — |
| `ReportMonthlyTrend` | HTTP | GET `/api/reporting/monthly-trend` | Internal | `sales.read` | — | — |
| `ReportTopProducts` | HTTP | GET `/api/reporting/top-products` | Internal | `sales.read` | — | — |
| `ReportOrdersByStatus` | HTTP | GET `/api/reporting/orders-by-status` | Internal | `sales.read` | — | — |
| `ReportRevenueByTerritory` | HTTP | GET `/api/reporting/revenue-by-territory` | Internal | `sales.read` | — | — |
| `ReportInventoryByCategory` | HTTP | GET `/api/reporting/inventory-by-category` | Internal | `sales.read` | — | — |
| `ReportDashboardCounts` | HTTP | GET `/api/reporting/dashboard-counts` | Internal | `sales.read` | — | — |
| `ReportProductProfitability` | HTTP | GET `/api/reporting/product-profitability` | Internal | `sales.read` | — | — |
| `ReportProductProfitabilityDetail` | HTTP | GET `/api/reporting/product-profitability-detail` | Internal | `sales.read` | — | — |
| `ReportProfitabilityByCategory` | HTTP | GET `/api/reporting/profitability-by-category` | Internal | `sales.read` | — | — |
| `ReportDiscountImpact` | HTTP | GET `/api/reporting/discount-impact` | Internal | `sales.read` | — | — |
| `ReportSlowMovers` | HTTP | GET `/api/reporting/slow-movers` | Internal | `sales.read` | — | — |
| `ReportSalesTrends` | HTTP | GET `/api/reporting/sales-trends` | Internal | `sales.read` | — | — |
| `ReportProductPriceHistory` | HTTP | GET `/api/reporting/product-price-history` | Internal | `sales.read` | — | — |
| `GetCustomerStats` | HTTP | GET `/api/customer-stats` | Internal | `sales.read` | — | — |
| `GetCustomerCountryBreakdown` | HTTP | GET `/api/customer-country-breakdown` | Internal | `sales.read` | — | — |
| `GetCustomerRegionBreakdown` | HTTP | GET `/api/customer-region-breakdown` | Internal | `sales.read` | — | — |
| `GetCustomerMonthlyRevenue` | HTTP | GET `/api/customer-monthly-revenue` | Internal | `sales.read` | — | — |
| `GetTopSpenders` | HTTP | GET `/api/customers/top-spenders` | Internal | `sales.read` | — | — |

### Shopping simulator

Source files: `ShoppingSimulatorControlFunction.cs`, `ShoppingSimulatorTimerFunction.cs`, `SimulationOrderQueueTrigger.cs`. 8 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `ShoppingSimulator_Status` | HTTP | GET `/api/shopping-simulator/status` | Internal | `admin.read` | — | — |
| `ShoppingSimulator_Start` | HTTP | POST `/api/shopping-simulator/start` | Internal | `admin.write` | shopping-simulator:simulator-started | — |
| `ShoppingSimulator_Stop` | HTTP | POST `/api/shopping-simulator/stop` | Internal | `admin.write` | shopping-simulator:simulator-stopped | — |
| `ShoppingSimulator_Results` | HTTP | GET `/api/shopping-simulator/results` | Internal | `admin.read` | — | — |
| `ShoppingSimulator_ClearQueue` | HTTP | POST `/api/shopping-simulator/clear-queue` | Internal | `admin.write` | shopping-simulator:queue-cleared (svc) | — |
| `ShoppingSimulator_Timer` | Timer | `0 * * * * *` | — | — | shopping-simulator:state-changed (table) | — |
| `SimulationOrder_QueueTrigger` | Queue | `simulation-order-queue` | — | — | shopping-simulator:state-changed (table) | — |
| `SimulationOrder_HttpStart` | HTTP | POST `/api/simulation/orders/start` | Internal | `admin.write` | — | — |

### Manufacturing simulation and planning

Source files: `ManufacturingControlFunction.cs`, `ManufacturingPlanningFunction.cs`, `WorkOrderOperationProcessorFunction.cs`, `SimulationMaintenanceFunction.cs`. 23 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `ManufacturingBegin` | HTTP | POST `/api/manufacturing/begin` | Internal | `manufacturing.write` | — | Also called by api-mcp (MCP tool proxy) |
| `ManufacturingStop` | HTTP | POST `/api/manufacturing/stop` | Internal | `manufacturing.write` | manufacturing-ops:simulation-stopped | Also called by api-mcp (MCP tool proxy) |
| `ManufacturingStatus` | HTTP | GET `/api/manufacturing/status` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `GetScrapConfig` | HTTP | GET `/api/manufacturing/scrap-config` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PutScrapConfig` | HTTP | PUT `/api/manufacturing/scrap-config/{locationId:int}` | Internal | `manufacturing.write` | manufacturing-ops:config-changed | Also called by api-mcp (MCP tool proxy) |
| `GetLocationConfig` | HTTP | GET `/api/manufacturing/location-config` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PutLocationConfig` | HTTP | PUT `/api/manufacturing/location-config/{locationId:int}` | Internal | `manufacturing.write` | manufacturing-ops:config-changed | Also called by api-mcp (MCP tool proxy) |
| `ManufacturingWorkforce` | HTTP | GET `/api/manufacturing/workforce` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy). When a Published roster exists for today, rostered workers are available at their rostered location and workers on approved leave show `on-leave` |
| `ManufacturingWorkforceRoster` | HTTP | GET `/api/manufacturing/workforce/roster` | Internal | `manufacturing.read` | — | Source: `ManufacturingRosterFunctions.cs`. `?date=` (default today): published roster and on-leave workers plus coverage (`locationId, locationName, shiftId, shift, departmentId, department, required, rostered, status`) |
| `RequestManufacturingHrReview` | HTTP | POST `/api/manufacturing/workforce/roster/hr-review` | Internal | `manufacturing.write` | `manufacturing-ops:hr-review-changed`, `people-agent:state-changed` | Requires `?date=yyyy-MM-dd` and gaps in a published roster. Queues a manual, date-scoped review if HR accepts Manufacturing requests. Status and aggregate decisions are returned by the roster GET. |
| `ManufacturingWorkforceDetail` | HTTP | GET `/api/manufacturing/workforce/detail` | Internal | `manufacturing.read` | — | Read-only; frontend initializes workforce through the explicit POST route |
| `ManufacturingWorkforceInitialize` | HTTP | POST `/api/manufacturing/workforce/initialize` | Internal | `manufacturing.write` | — | Explicitly initializes workforce data from `HumanResources` |
| `ManufacturingGetScrapEvents` | HTTP | GET `/api/manufacturing/scrap-events` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `ManufacturingGetVendorQuality` | HTTP | GET `/api/manufacturing/vendor-quality` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `ManufacturingGetVendorQualityById` | HTTP | GET `/api/manufacturing/vendor-quality/{vendorId:int}` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanFeasibility` | HTTP | GET `/api/plan/feasibility/{productId:int}` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanFeasibilityAll` | HTTP | GET `/api/plan/feasibility` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanCostAnalysis` | HTTP | GET `/api/plan/cost/{productId:int}` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanCurrentManufacturingCost` | HTTP | GET `/api/plan/cost/{productId:int}/current` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanCatalog` | HTTP | GET `/api/plan/catalog` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanOverstock` | HTTP | GET `/api/plan/overstock` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanThinMargin` | HTTP | GET `/api/plan/thin-margin` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanShortageForeceast` | HTTP | GET `/api/plan/shortage-forecast` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `PlanReorderRecommendations` | HTTP | GET `/api/plan/reorder-recommendations` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `WorkOrderOperationProcessor` | Queue | `production-wo-queue` | — | — | manufacturing-ops:shortage-updated; manufacturing-ops:routing-updated; manufacturing-ops:scrap-event; manufacturing-ops:wo-completed; warehouse:inventory-updated; manufacturing-ops:state-changed (table) | — |
| `SimulationMaintenance_Timer` | Timer | `0 * * * * *` (also on startup) | — | — | manufacturing-agent, finance-agent (table writes) | Table-backed manufacturing and finance agent auto-shutoff and proposal expiry (finance proposals expire after 24 hours); no SQL simulator initialization; once a day from 03:00 UTC it deletes timecards older than 120 days |

### Manufacturing agent and proposals

Source files: `ManufacturingAgentConfigFunctions.cs`, `ManufacturingAgentRunFunctions.cs`, `ManufacturingAgentQueueTrigger.cs`, `ManufacturingProposalFunctions.cs`. 14 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GetManufacturingAgentConfig` | HTTP | GET `/api/manufacturing/agent-config` | Internal | `manufacturing.read` | — | Read-only: reports Mode=Off once AutoShutoffAt has passed; `SimulationMaintenance_Timer` persists it |
| `PutManufacturingAgentConfig` | HTTP | PUT `/api/manufacturing/agent-config` | Internal | `manufacturing.write` | manufacturing-agent:config-changed; manufacturing-agent:state-changed (table) | — |
| `GetManufacturingAgentRuns` | HTTP | GET `/api/manufacturing/agent-runs` | Internal | `manufacturing.read` | — | — |
| `PostManufacturingAgentStep` | HTTP | POST `/api/manufacturing/agent-runs/{id}/step` | Internal | `manufacturing.write` | manufacturing-agent:step-updated; manufacturing-agent:state-changed (run table) | — |
| `GetManufacturingAgentQueueStatus` | HTTP | GET `/api/manufacturing/agent-queue-status` | Internal | `manufacturing.read` | — | — |
| `ClearManufacturingAgentQueue` | HTTP | DELETE `/api/manufacturing/agent-queue` | Internal | `manufacturing.write` | manufacturing-agent:queue-cleared | — |
| `ClearManufacturingAgentPoisonQueue` | HTTP | DELETE `/api/manufacturing/agent-queue/poison` | Internal | `manufacturing.write` | manufacturing-agent:poison-queue-cleared | — |
| `ManufacturingAgentQueue_QueueTrigger` | Queue | `manufacturing-agent-queue` | — | — | manufacturing-agent:run-started; manufacturing-agent:run-completed; manufacturing-agent:state-changed (run table) | — |
| `GetManufacturingProposals` | HTTP | GET `/api/manufacturing/proposals` | Internal | `manufacturing.read` | — | — |
| `RejectAllManufacturingProposals` | HTTP | POST `/api/manufacturing/proposals/reject-all` | Internal | `manufacturing.write` | manufacturing-agent:state-changed (proposal table) | — |
| `ApproveAllManufacturingProposals` | HTTP | POST `/api/manufacturing/proposals/approve-all` | Internal | `manufacturing.write` | manufacturing-agent:state-changed (proposal table) | — |
| `CreateManufacturingProposal` | HTTP | POST `/api/manufacturing/proposals` | Internal | `manufacturing.write` | manufacturing-agent:state-changed (proposal table) | Also called by api-mcp (MCP tool proxy) |
| `ApproveManufacturingProposal` | HTTP | POST `/api/manufacturing/proposals/{id}/approve` | Internal | `manufacturing.write` | manufacturing-agent:state-changed (proposal table) | — |
| `RejectManufacturingProposal` | HTTP | POST `/api/manufacturing/proposals/{id}/reject` | Internal | `manufacturing.write` | manufacturing-agent:state-changed (proposal table) | — |

### Finance agent and proposals

Source files: `FinanceAgentConfigFunctions.cs`, `FinanceAgentRunFunctions.cs`, `FinanceAgentQueueTrigger.cs`, `FinanceProposalFunctions.cs`. 14 functions. The hosted AI Finance Manager is invoked at `FINANCE_AGENT_ENDPOINT`; reviews are queued by the `DatabaseChanges` `Finance.Account` trigger (cash below `cashFloorUsd`, or runway below `minRunwayDays`) or manually.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GetFinanceAgentConfig` | HTTP | GET `/api/finance/agent-config` | Internal | `finance.read` | — | Read-only: mode, auto-shutoff and trigger thresholds; reports Mode=Off once AutoShutoffAt has passed. Read by api-mcp's finance autonomy guard |
| `PutFinanceAgentConfig` | HTTP | PUT `/api/finance/agent-config` | Internal | `finance.write` | finance-agent:config-changed; finance-agent:state-changed (table) | Body `{mode, autoShutoffHours?, cashFloorUsd?, minRunwayDays?, cooldownHours?}` |
| `GetFinanceAgentRuns` | HTTP | GET `/api/finance/agent-runs` | Internal | `finance.read` | — | Same query parameters as the manufacturing activity feed (history, status, cursor, from, to, search, summary). Runs queued by an HR hand-off have trigger `hr-handoff` and `sourceHandoffId` |
| `StartFinanceAgentRun` | HTTP | POST `/api/finance/agent-runs` | Internal | `finance.write` | finance-agent:run-queued; finance-agent:state-changed (run table) | Manual review: 202 `{runId}`; 409 when the mode is Off or a review is pending, running or retrying |
| `PostFinanceAgentStep` | HTTP | POST `/api/finance/agent-runs/{id}/step` | Internal | `finance.write` | finance-agent:step-updated; finance-agent:state-changed (run table) | Hosted agent progress callback |
| `GetFinanceAgentQueueStatus` | HTTP | GET `/api/finance/agent-queue-status` | Internal | `finance.read` | — | — |
| `ClearFinanceAgentQueue` | HTTP | DELETE `/api/finance/agent-queue` | Internal | `finance.write` | finance-agent:queue-cleared | — |
| `ClearFinanceAgentPoisonQueue` | HTTP | DELETE `/api/finance/agent-queue/poison` | Internal | `finance.write` | finance-agent:poison-queue-cleared | — |
| `FinanceAgentQueue_QueueTrigger` | Queue | `finance-agent-queue` | — | — | finance-agent:run-started; finance-agent:proposal-created; finance-agent:proposal-decided (Guided skip); finance-agent:run-completed; finance-agent:state-changed (run/proposal tables) | Validated `recommendedActions` become proposals (ProposePending/Guided); unknown kinds or invalid parameters become advisory. Shared model-capacity backoff on throttling |
| `GetFinanceProposals` | HTTP | GET `/api/finance/proposals` | Internal | `finance.read` | — | `?status=pending` (default, hides expired) or `all`. HR-tagged proposals include review availability and any `hrReview` status and aggregate decision counts. |
| `ApproveFinanceProposal` | HTTP | POST `/api/finance/proposals/{id}/approve` | Internal | `finance.write` | finance-agent:proposal-decided; finance-agent:state-changed (proposal table) | Executable proposals run through `FinanceActionService` as the approving user (executed/failed); advisory ones are acknowledged |
| `RejectFinanceProposal` | HTTP | POST `/api/finance/proposals/{id}/reject` | Internal | `finance.write` | finance-agent:proposal-decided; finance-agent:state-changed (proposal table) | — |
| `ApproveAllFinanceProposals` | HTTP | POST `/api/finance/proposals/approve-all` | Internal | `finance.write` | finance-agent:proposal-decided; finance-agent:state-changed (proposal table) | Up to 20 pending proposals: executes executable ones and acknowledges advisory ones |
| `RejectAllFinanceProposals` | HTTP | POST `/api/finance/proposals/reject-all` | Internal | `finance.write` | finance-agent:proposal-decided; finance-agent:state-changed (proposal table) | — |
| `HandoffFinanceProposal` | HTTP | POST `/api/finance/proposals/{id}/handoff` | Internal | `finance.write` | `people-agent:state-changed`, `finance-agent:hr-review-changed` | Requests HR review for an HR-tagged proposal (trigger `finance-handoff`); deduplicated per proposal. Manual requests require `ManualOnly` or `AutomaticAndManual`; automatic sends require `AutomaticAndManual`. |

### AI HR Assistant and agent hand-offs

Source files: `PeopleAgentConfigFunctions.cs`, `PeopleAgentRunFunctions.cs`, `PeopleAgentQueueTrigger.cs`, `PeopleProposalFunctions.cs`. 15 functions (plus `HandoffFinanceProposal` above). The hosted AI HR Assistant (`people-agent`) is invoked at `PEOPLE_AGENT_ENDPOINT`. Runs are queued manually, by the weekly roster, timecard-exception and coverage-gap triggers (`PeopleAgentTrigger`, honouring `enabled`, per-trigger switches, `maxRunsPerDay` and the per-location coverage cool-down) or by a Finance hand-off. Every push on the `people-agent` group is the generic `people-agent-changed` signal.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GetPeopleAgentConfig` | HTTP | GET `/api/people/agent-config` | Internal | `people.read` | — | Mode (ReadOnly, ProposePending, FullyAutonomous), enabled, triggers, thresholds, `financeCollaboration` and `acceptManufacturingRequests` |
| `PutPeopleAgentConfig` | HTTP | PUT `/api/people/agent-config` | Internal | `people.write` | `people-agent:state-changed`, `finance-agent:hr-review-changed`, `manufacturing-ops:hr-review-changed` | Validated partial update; `financeCollaboration` accepts `Disabled`, `ManualOnly` or `AutomaticAndManual`. |
| `GetPeopleAgentRuns` | HTTP | GET `/api/people/agent-runs` | Internal | `people.read` | — | `{items}` of recent runs (`?limit=`, max 50) |
| `StartPeopleAgentRun` | HTTP | POST `/api/people/agent-runs` | Internal | `people.write` | people-agent (run table) | Body `{trigger?: manual\|weekly-roster, prompt?, from?, to?}` → 202 run; 409 when disabled, the trigger is off or a run is active; 429 when the daily budget is used |
| `GetPeopleAgentRun` | HTTP | GET `/api/people/agent-runs/{id}` | Internal | `people.read` | — | The run's fields plus `proposals` and `handoffs`; proposed pay is shown only with `people.pay.read` |
| `PostPeopleAgentStep` | HTTP | POST `/api/people/agent-runs/{id}/step` | Internal | `people.write` | people-agent (run table) | Hosted agent progress callback |
| `GetPeopleAgentQueueStatus` | HTTP | GET `/api/people/agent-queue-status` | Internal | `people.read` | — | — |
| `ClearPeopleAgentQueue` | HTTP | DELETE `/api/people/agent-queue` | Internal | `people.write` | people-agent | — |
| `ClearPeopleAgentPoisonQueue` | HTTP | DELETE `/api/people/agent-queue/poison` | Internal | `people.write` | people-agent | — |
| `PeopleAgentQueue_QueueTrigger` | Queue | `people-agent-queue` | — | — | people-agent (run/proposal tables) | Validated proposals (ProposePending/FullyAutonomous); FullyAutonomous auto-executes only `roster_assignment` and `approve_timecards`, never pay. Shared model-capacity backoff on throttling |
| `GetPeopleProposals` | HTTP | GET `/api/people/proposals` | Internal | `people.read` | — | `?status=` (default `all`) |
| `ApprovePeopleProposal` | HTTP | POST `/api/people/proposals/{id}/approve` | Internal | `people.write` | people-agent (proposal table) | `pay_adjustment` also needs `people.pay.write`. Roster, timecard, time-off and pay proposals execute through the HR services as the approver; advisory, transfer and hiring requests are acknowledged |
| `RejectPeopleProposal` | HTTP | POST `/api/people/proposals/{id}/reject` | Internal | `people.write` | people-agent (proposal table) | — |
| `HandoffPeopleProposal` | HTTP | POST `/api/people/proposals/{id}/handoff` | Internal | `people.write` | people-agent; finance-agent:run-queued | Queues an AI Finance Manager run (trigger `hr-handoff`) → `{handoffId, targetAgent:'finance-agent', targetRunId}`; 409 when Finance is Off |
| `GetAgentHandoffs` | HTTP | GET `/api/people/handoffs` | Internal | `people.read` | — | `{items}` of agent hand-offs |

### People (HR)

Source files: `PeopleFunctions.cs`, `PeopleTimeFunctions.cs`, `PeopleStaffingFunctions.cs`, `PeopleCompensationFunctions.cs`, `PeopleRecruitingFunctions.cs`, `PeopleTimekeepingTimerFunction.cs`. 27 functions. Data lives in the `People` schema and `HumanResources` tables. Every write pushes the generic `people-changed` signal on the `people` group (no record identifiers or values).

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `PeopleOverview` | HTTP | GET `/api/people/overview` | Internal | `people.read` | — | Headcount by department, open timecard exceptions, pending time off, uncovered shifts in the next 7 days, current pay period and `payPeriods` (all, newest first) |
| `PeopleEmployees` | HTTP | GET `/api/people/employees` | Internal | `people.read` | — | `?search=&departmentId=&shiftId=&type=hourly\|salaried&current=true&first=&after=` keyset page; no pay or sensitive fields |
| `PeopleEmployeeProfile` | HTTP | GET `/api/people/employees/{id:int}` | Internal | `people.read` | — | `pay` only with `people.pay.read`; `sensitive` only with `people.write`; NationalIDNumber is always masked |
| `PeopleOrgChart` | HTTP | GET `/api/people/org-chart` | Internal | `people.read` | — | `?rootId=`; at most 300 nodes |
| `PeopleDepartments` | HTTP | GET `/api/people/departments` | Internal | `people.read` | — | Departments, shifts and current headcount per department and shift |
| `PeopleTransferEmployee` | HTTP | PUT `/api/people/employees/{id:int}/assignment` | Internal | `people.write` | people:people-changed | Body `{departmentId, shiftId, startDate, reason}` via `People.usp_TransferEmployee`; 409 for a same or overlapping assignment |
| `PeopleTimecards` | HTTP | GET `/api/people/timecards` | Internal | `people.read` | — | `?payPeriodId=&status=&exception=any\|none\|<code>&departmentId=&first=&after=` → `{items, nextCursor, summary}` |
| `PeopleTimecardDecision` | HTTP | POST `/api/people/timecards/{id:long}/decision` | Internal | `people.write` | people:people-changed | Body `{decision: approve\|reject\|correct, reason?, clockIn?, clockOut?, breakMinutes?}`; corrections recompute hours and exceptions; 409 when the pay period is locked |
| `PeopleApproveCleanTimecards` | HTTP | POST `/api/people/timecards/approve-clean` | Internal | `people.write` | people:people-changed | Body `{payPeriodId, timecardIds?}`: approves Submitted cards without exceptions in an Open period → `{approved}` |
| `PeopleTimeOff` | HTTP | GET `/api/people/time-off` | Internal | `people.read` | — | `?status=&from=&to=` |
| `PeopleCreateTimeOff` | HTTP | POST `/api/people/time-off` | Internal | `people.write` | people:people-changed | Body `{businessEntityId, type, startDate, endDate, hours, note?}` → 201; rejects overlaps and insufficient balance |
| `PeopleTimeOffDecision` | HTTP | POST `/api/people/time-off/{id:int}/decision` | Internal | `people.write` | people:people-changed | Body `{decision: approve\|reject, note?}` via `People.usp_DecideTimeOff`; an approval cancels overlapping roster assignments and may queue a coverage-gap review |
| `PeopleRoster` | HTTP | GET `/api/people/roster` | Internal | `people.read` | — | `?from=&to=&locationId=&departmentId=` (default 7 days) → `{items}` assignments |
| `PeopleRosterAssignments` | HTTP | POST `/api/people/roster/assignments` | Internal | `people.write` | people:people-changed | One `{action: create\|move\|cancel, …}` or a batch (array or `{assignments, source?, agentRunId?, proposalId?}` → created plus rejected with reasons); enforces double booking, approved leave, location qualification, 10-hour rest (Night spans midnight) and at most 6 consecutive days (400 `{error, reasons}`) |
| `PeopleRosterPublish` | HTTP | POST `/api/people/roster/publish` | Internal | `people.write` | people:people-changed; manufacturing-ops:roster-published | Body `{from, to, onlySource?, agentRunId?}`: Draft → Published → `{published}` |
| `PeopleStaffingCoverage` | HTTP | GET `/api/people/staffing/coverage` | Internal | `people.read` | — | `?from=&to=` (default 14 days): required versus rostered per location and shift, from `People.vStaffingDemand` |
| `PeopleStaffingCandidates` | HTTP | GET `/api/people/staffing/candidates` | Internal | `people.read` | — | `?workDate=&shiftId=&departmentId=&locationId=`: qualified, available hourly employees with eligibility reasons, ranked |
| `PeopleCompensationSummary` | HTTP | GET `/api/people/compensation/summary` | Internal | `people.pay.read` | — | Pay bands, department averages and equity by department/shift/tenure (groups under 5 employees suppressed; never by gender, age or marital status), recent changes and payroll reconciliation |
| `PeoplePayHistory` | HTTP | GET `/api/people/employees/{id:int}/pay-history` | Internal | `people.pay.read` | — | — |
| `PeoplePayChange` | HTTP | POST `/api/people/pay-changes` | Internal | `people.pay.write` | people:people-changed | Body `{businessEntityId, rate, payFrequency, effectiveDate, reason}`; new `EmployeePayHistory` row only |
| `PeoplePayrollRuns` | HTTP | GET `/api/people/payroll/runs` | Internal | `people.pay.read` | — | Latest 50 runs |
| `PeoplePayrollRun` | HTTP | GET `/api/people/payroll/runs/{id:int}` | Internal | `people.pay.read` | — | Run with per-employee lines |
| `PeopleCreatePayrollRun` | HTTP | POST `/api/people/payroll/runs` | Internal | `people.pay.write` | people:people-changed | Body `{payPeriodId}` → 201 Draft run (recomputed while Draft): salaried pay, indirect hours (approved timecard hours minus operation-posted pay), overtime premium (×0.5) and paid leave |
| `PeopleApprovePayrollRun` | HTTP | POST `/api/people/payroll/runs/{id:int}/approve` | Internal | `people.pay.write` | people:people-changed; finance (ledger) | Posts each line to `Finance.usp_PostCashEntry` (Category `Payroll`, SourceType `PayrollRun`, idempotent ReferenceId `PAYRUN-{runId}-{beid}`), then marks the run Posted |
| `PeopleRecruitingCandidates` | HTTP | GET `/api/people/recruiting/candidates` | Internal | `people.read` | — | `HumanResources.JobCandidate` résumé summaries; no address, phone or email |
| `PeopleRecruitingCandidate` | HTTP | GET `/api/people/recruiting/candidates/{id:int}` | Internal | `people.read` | — | Parsed résumé (skills, employment, education); no contact data |
| `PeopleTimekeeping_Timer` | Timer | `0 0 2 * * *` | — | — | people (timecard table) | Rolls pay periods (locks an ended Open period on the third day of the next; keeps 28 days ahead), generates yesterday's Submitted timecards from the Published roster (hourly) and weekdays (salaried), and queues an AI HR Assistant `timecard-exceptions` review when open exceptions reach 10. No HTTP self-calls |

### Manufacturing content

Source files: `GenerateManufacturingInstructions.cs`, `GenerateManufacturingDiagram.cs`, `GenerateManufacturingPartSheet.cs`, `GenerateManufacturingPartDiagram.cs`, `GetManufacturingPartDocuments.cs`, `ExportManufacturingIllustrations.cs`. 6 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `GenerateManufacturingInstructions` | HTTP | POST `/api/manufacturing/content/instructions/generate` | Internal | `manufacturing.write` | — | — |
| `GenerateManufacturingDiagram` | HTTP | POST `/api/manufacturing/content/diagrams/generate` | Internal | `manufacturing.write` | — | — |
| `GenerateManufacturingPartSheet` | HTTP | POST `/api/manufacturing/content/parts/instructions/generate` | Internal | `manufacturing.write` | — | — |
| `GenerateManufacturingPartDiagram` | HTTP | POST `/api/manufacturing/content/parts/diagrams/generate` | Internal | `manufacturing.write` | — | — |
| `GetManufacturingPartDocuments` | HTTP | GET `/api/manufacturing/parts/{productId:int}/documents` | Internal | `manufacturing.read` | — | — |
| `ExportManufacturingIllustrations` | HTTP | GET,POST `/api/manufacturing/illustrations/export` | Internal | `manufacturing.read` | — | — |

### Warehouse

Source files: `WarehouseFunction.cs`, `WarehouseOperationProcessorFunction.cs`. 14 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `WarehouseInitialize` | HTTP | POST `/api/warehouse/initialize` | Internal | `manufacturing.write` | — | — |
| `WarehouseStatus` | HTTP | GET `/api/warehouse/status` | Internal | `manufacturing.read` | — | Read-only; frontend initializes warehouse through `WarehouseInitialize` |
| `WarehouseActiveOperations` | HTTP | GET `/api/warehouse/active` | Internal | `manufacturing.read` | — | — |
| `WarehouseWorkforce` | HTTP | GET `/api/warehouse/workforce` | Internal | `manufacturing.read` | — | Read-only; frontend initializes warehouse through `WarehouseInitialize` |
| `WarehouseWorkforceDetail` | HTTP | GET `/api/warehouse/workforce/detail` | Internal | `manufacturing.read` | — | — |
| `WarehouseMetrics` | HTTP | GET `/api/warehouse/metrics` | Internal | `manufacturing.read` | — | — |
| `WarehouseDamageEvents` | HTTP | GET `/api/warehouse/damage-events` | Internal | `manufacturing.read` | — | — |
| `WarehouseGetSubcategoryConfig` | HTTP | GET `/api/warehouse/subcategory-config` | Internal | `manufacturing.read` | — | Read-only; frontend initializes warehouse through `WarehouseInitialize` |
| `WarehouseUpdateSubcategoryConfig` | HTTP | PUT `/api/warehouse/subcategory-config/{id}` | Internal | `manufacturing.write` | warehouse:config-changed | — |
| `WarehouseGetSupplierReceiveConfig` | HTTP | GET `/api/warehouse/supplier-receive-config` | Internal | `manufacturing.read` | — | Read-only; frontend initializes warehouse through `WarehouseInitialize` |
| `WarehouseUpdateSupplierReceiveConfig` | HTTP | PUT `/api/warehouse/supplier-receive-config/{id}` | Internal | `manufacturing.write` | — | — |
| `WarehouseGetDamageConfig` | HTTP | GET `/api/warehouse/damage-config` | Internal | `manufacturing.read` | — | Read-only; frontend initializes warehouse through `WarehouseInitialize` |
| `WarehouseUpdateDamageConfig` | HTTP | PUT `/api/warehouse/damage-config/{operationType}` | Internal | `manufacturing.write` | — | — |
| `WarehouseOperationProcessor` | Queue | `warehouse-ops-queue` | — | — | warehouse:operation-completed; warehouse:state-changed (table) | — |

### Supply chain and purchase orders

Source files: `SupplyChainControlFunction.cs`, `PurchaseOrderProcessorFunction.cs`. 13 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `SupplyChainGetVendors` | HTTP | GET `/api/supply/vendors` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainGetVendor` | HTTP | GET `/api/supply/vendors/{vendorId}` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainGetCatalog` | HTTP | GET `/api/supply/catalog` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainGetCatalogByProduct` | HTTP | GET `/api/supply/catalog/{productId:int}` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainGetQuote` | HTTP | GET `/api/supply/quote` | Internal | `manufacturing.read` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainPlaceOrder` | HTTP | POST `/api/supply/order` | Internal | `manufacturing.write` | supply-chain:po-created | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainCancelOrder` | HTTP | DELETE `/api/supply/order/{orderId}` | Internal | `manufacturing.write` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainInitialize` | HTTP | POST `/api/supply/initialize` | Internal | `manufacturing.write` | — | — |
| `SupplyChainRestock` | HTTP | POST `/api/supply/restock/{vendorId}` | Internal | `manufacturing.write` | — | Also called by api-mcp (MCP tool proxy) |
| `SupplyChainGetConfig` | HTTP | GET `/api/supply/config` | Internal | `manufacturing.read` | — | — |
| `SupplyChainPutConfig` | HTTP | PUT `/api/supply/config` | Internal | `manufacturing.write` | — | — |
| `SupplyChainReorderAll` | HTTP | POST `/api/supply/reorder-all` | Internal | `manufacturing.write` | supply-chain:po-created | — |
| `PurchaseOrderProcessor` | Queue | `supply-chain-orders-queue` | — | — | supply-chain:po-status-changed; supply-chain:state-changed (table); finance:transaction | — |

### Finance ledger, analytics and actions

Source file: `FinanceFunctions.cs`. 16 functions. All require `finance.read` / `finance.write` (`finance-admin`, `executive-admin`). See [cash ledger](../features/finance/cash-ledger.md).

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `FinanceOverview` | HTTP | GET `/api/finance/overview` | Internal | `finance.read` | — | Cash position by currency (USD-converted), period inflow/outflow, opening balance |
| `FinanceCashFlow` | HTTP | GET `/api/finance/cashflow` | Internal | `finance.read` | — | `?from&to&bucket` (hour, day or week) cash in/out over time by category |
| `FinanceBreakdown` | HTTP | GET `/api/finance/breakdown/{dimension}` | Internal | `finance.read` | — | Net cash grouped by category, sourceType, vendor, product, productCategory, productSubcategory, employee, department, location, territory, territoryGroup, store, channel or currency; optional drill filters |
| `FinanceWorkingCapital` | HTTP | GET `/api/finance/working-capital` | Internal | `finance.read` | — | Receivables (unshipped orders), payables and open POs |
| `FinanceLedger` | HTTP | GET `/api/finance/ledger` | Internal | `finance.read` | — | Filtered, cursor-paged attributed ledger (`Finance.vCashLedgerDetail`) |
| `FinanceLedgerEntry` | HTTP | GET `/api/finance/ledger/{entryId:long}` | Internal | `finance.read` | — | Single attributed entry |
| `FinanceAdjustment` | HTTP | POST `/api/finance/adjustments` | Internal | `finance.write` | finance:transaction | Manual Adjustment entry `{currencyCode,amount,description}`; human-only (not a hosted-agent tool) |
| `FinanceProductMargins` | HTTP | GET `/api/finance/analytics/product-margins` | Internal | `finance.read` | — | `?from&to&sort&top&productCategoryId`; flags below-cost list prices |
| `FinancePromotionPerformance` | HTTP | GET `/api/finance/analytics/promotions` | Internal | `finance.read` | — | Discount given away per promotion |
| `FinanceShipMethodCosts` | HTTP | GET `/api/finance/analytics/ship-methods` | Internal | `finance.read` | — | Freight charged vs ship-method cost |
| `FinanceStoreProfitability` | HTTP | GET `/api/finance/analytics/stores` | Internal | `finance.read` | — | Gross profit, unshipped value and credit-hold status per B2B store |
| `FinancePayrollSummary` | HTTP | GET `/api/finance/analytics/payroll` | Internal | `finance.read` | — | Payroll by department |
| `FinanceChangeListPrice` | HTTP | POST `/api/finance/actions/list-price` | Internal | `finance.write` | finance:finance-action | `{productId,newListPrice,reason}` via `FinanceActionService` |
| `FinanceDiscontinueProduct` | HTTP | POST `/api/finance/actions/discontinue-product` | Internal | `finance.write` | finance:finance-action | `{productId,reason}`; storefront and generators then skip the product |
| `FinanceAdjustPromotion` | HTTP | POST `/api/finance/actions/promotion` | Internal | `finance.write` | finance:finance-action | `{specialOfferId,newDiscountPct?,endNow,reason}` |
| `FinanceSetStoreCreditHold` | HTTP | POST `/api/finance/actions/store-credit-hold` | Internal | `finance.write` | finance:finance-action | `{storeId,creditHold,reason}`; held stores cannot place new B2B orders |

### Simulator reset and transaction archive

Source files: `SimulatorControlFunction.cs`, `TransactionHistoryArchiveFunction.cs`. 2 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `SimulatorsReset` | HTTP | POST `/api/simulators/reset` | Internal | `admin.write` | supply-chain/shopping-simulator:state-changed (svc resets) | Also called by api-mcp (MCP tool proxy). Does not touch the cash ledger |
| `ArchiveTransactionHistoryHttp` | HTTP | POST `/api/archive/trigger` | Internal | `admin.write` | — | User-initiated: INSERTs TransactionHistory >1 yr into archive and DELETEs originals |

### Help Me Choose and AI chat

Source files: `HelpMeChooseFunctions.cs`, `AIAgentFunctions.cs`. 5 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `HelpMeChooseQuestions` | HTTP | POST `/api/helpme/questions` | Public | — | — | — |
| `HelpMeChooseRecommend` | HTTP | POST `/api/helpme/recommend` | Public | — | — | — |
| `HelpMeChooseCatalogMeta` | HTTP | GET `/api/helpme/catalog-meta` | Public | — | — | — |
| `AIAgentChat` | HTTP | POST `/api/agent/chat` | Public | — | — | — |
| `AIAgentStatus` | HTTP | GET `/api/agent/status` | Public | — | — | — |

### AI quality

Source file: `AiQualityFunctions.cs`. 2 functions. Both are executive-admin only, read Foundry evaluation results with the runtime managed identity and return scores, labels and counts only — never prompts, responses or judge reasoning. Only evals tagged `app=adventureworks` are visible. See [AI quality testing](../testing/ai-quality.md).

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `AiQualityRuns` | HTTP | GET `/api/ai-quality/runs` | Internal | `monitoring.read` | — | Executive-admin role; latest runs across AdventureWorks evals (bounded) |
| `AiQualityRun` | HTTP | GET `/api/ai-quality/evals/{evalId}/runs/{runId}` | Internal | `monitoring.read` | — | Executive-admin role; per-item scores (up to 100 items); 404 for other apps' evals |

### Monitoring

Source file: `MonitoringFunctions.cs`. These routes back the Business Management Portal's `/monitoring` page and read observed telemetry with the runtime managed identity. See [monitoring](../operations/monitoring.md).

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `MonitoringSummary` | HTTP | GET `/api/monitoring/summary` | Internal | `monitoring.read` | — | Executive-admin role |
| `MonitoringTrace` | HTTP | GET `/api/monitoring/traces/{traceId}` | Internal | `monitoring.read` | — | Executive-admin role |
| `MonitoringCaptureStatus` | HTTP | GET `/api/monitoring/capture` | Internal | `monitoring.read` | — | Executive-admin role |
| `MonitoringCaptureStart` | HTTP | POST `/api/monitoring/capture` | Internal | `monitoring.write` | utilities:monitoring-capture-changed | Executive-admin role |
| `MonitoringCaptureStop` | HTTP | DELETE `/api/monitoring/capture/{id}` | Internal | `monitoring.write` | utilities:monitoring-capture-changed* | Executive-admin role |

### Platform: health, OpenAPI, sitemap, seed status and real-time

Source files: `HealthCheckFunction.cs`, `OpenApiFunction.cs`, `SitemapFunction.cs`, `SeedJobStatusFunction.cs`, `WebPubSubNegotiateFunction.cs`, `DatabaseChangeNotifications.cs`, `UtilityLifecycleNotifications.cs`. 10 functions.

| Function | Trigger | Method and route / source | Tier | Scope | Web PubSub push | Notes |
|---|---|---|---|---|---|---|
| `HealthCheck` | HTTP | GET `/api/health` | Public | — | — | — |
| `DependencyReadiness` | HTTP | GET `/api/health/readiness` | Public | — | — | — |
| `GetOpenApiSpec` | HTTP | GET `/api/openapi.json` | Public | — | — | — |
| `GetSwaggerUI` | HTTP | GET `/api/swagger/ui` | Public | — | — | — |
| `GetSitemap` | HTTP | GET `/api/sitemap.xml` | Public | — | — | — |
| `SeedJobStatus` | HTTP | GET `/api/seed/status` | Public | — | — | — |
| `NegotiateWebPubSub` | HTTP | GET `/api/webpubsub/negotiate` | Authenticated | `realtime.connect` | — | — |
| `DatabaseChanges` | Event Hubs | `%SQL_CHANGES_EVENT_HUB%` (`sql-changes`), consumer group `functions` | — | — | mapped groups:database-changed (coalesced per entity); for `SalesOrderHeader` inserts: orders:order-placed; manufacturing-agent:run-created*; manufacturing-agent:state-changed (run table)*; promotions:state-changed (counter); for `Finance.Account` changes: finance-agent:state-changed (config/run tables)* | Azure SQL Change Event Streaming CloudEvents; a `Finance.Account` change evaluates the AI Finance Manager cash trigger (config table read first; SQL cash/runway read only when the mode is not Off and the cooldown has elapsed; ETag-claimed so at most one review is queued on `finance-agent-queue`); a `Production.WorkOrderRouting` change runs the staffing coverage check (throttled to once per 5 minutes) and may queue an AI HR Assistant `coverage-gap` review; reads table and operation, plus order key columns for header inserts; idempotent order steps via `awOrderPlacements`; exponential-backoff retry (5) |
| `RegisterUtilityLifecycle` | Durable activity | — | — | — | utilities:utility-status-changed | — |
| `ObserveUtilityLifecycle` | Queue | `utility-status-queue` | — | — | utilities:utility-status-changed | — |
