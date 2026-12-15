---
title: Cash ledger and finance drill-downs
summary: SQL cash ledger that records every simulator cash movement once with full attribution, plus the Admin portal Finance page, drill-down analytics and audited finance actions that let a Finance Manager discover why cash is falling.
audience: [developer, demo-presenter]
components: [api-functions, api-mcp, app-admin, seed-job]
related:
  - docs/features/finance/ai-finance-manager.md
  - docs/features/finance/reporting.md
  - docs/features/supply-chain/supply-chain.md
  - docs/features/manufacturing/production-simulation.md
  - docs/features/warehouse/warehouse-operations.md
---

# Cash ledger and finance drill-downs

## What it does

AdventureWorks keeps a company cash position per currency. Each real-world cash event from the
simulations is posted **once** to an attributed ledger in the SQL `Finance` schema:

| Category | Direction | Posted by | When |
|---|---|---|---|
| `Opening` | In | Seed job (`Finance.usp_SeedOpeningBalance`) | Once: lifetime gross profit on historical finished-goods sales |
| `Revenue` | In | Order pipeline (`ProcessSalesOrderStatus`) | When an order **ships** (net proceeds in the order currency) |
| `Procurement` / `ProcurementRefund` | Out / in | [Supply chain](../supply-chain/supply-chain.md) | When a purchase order is **approved** (TotalDue incl. freight) / rejected after approval |
| `ManufacturingOverhead` | Out | [Production simulation](../manufacturing/production-simulation.md) | Work-order completion |
| `Payroll`, `Scrap` | Out | Production routing operations | Per operation |
| `WarehouseDamage` | Out | [Warehouse](../warehouse/warehouse-operations.md) | Damage write-offs |
| `Adjustment` | In / out | Finance users (`POST finance/adjustments`) | On demand, with a mandatory reason |

Balances may go negative. There are no fees or interest.

### Why cash can go negative (the demo story)

Suppliers are paid when a purchase order is approved, while customer cash only arrives when an
order ships. Under a busy simulator, procurement runs ahead of shipments, so cash falls even when the
underlying business is profitable: this is a **working-capital timing** effect. Structural causes sit
on top of it: products listed below standard cost, generous promotions, expensive freight, unprofitable
or slow stores, and payroll. The Finance page and the [AI Finance Manager](ai-finance-manager.md)
separate the two.

## Try it

**UI:** sign in to the Admin portal as **Wendy** (`wendy0@adventure-works.com`, finance-admin) or
Ken, then open **Finance** (header, between Stores and Reports). Jean (it-admin) sees the link greyed
out. The page shows the cash position, a cash-flow chart, breakdowns by any dimension, working
capital, a searchable ledger, analysis drill-downs and the AI Finance Manager tab.

**API:**

```bash
python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path /api/finance/overview

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path '/api/finance/breakdown/vendor?direction=out&category=Procurement&top=10'

python3 scripts/utilities/azure-auth.py request --identity finance \
  --resource functions --path '/api/finance/analytics/product-margins?sort=list-margin&top=20'

# Expect 403: Jean has no finance.read
python3 scripts/utilities/azure-auth.py request --identity it-admin \
  --resource functions --path /api/finance/overview
```

## How it works

```mermaid
flowchart LR
    SO["Order shipped"] -->|Revenue| P["BankService<br/>Finance.usp_PostCashEntry"]
    PO["PO approved / rejected"] -->|Procurement / refund| P
    MFG["Production overhead, payroll, scrap"] --> P
    WH["Warehouse damage"] --> P
    ADJ["Finance adjustment"] --> P
    P --> L[("Finance.CashLedger")]
    P --> A[("Finance.Account")]
    L --> V["Finance.vCashLedgerDetail"]
    V --> R["FinanceReportingService<br/>FinanceAnalyticsService"]
    A -->|CES| EV["Web PubSub: finance"]
    A -->|CES| AG["AI Finance Manager trigger"]
```

- **Idempotent posting.** `Finance.usp_PostCashEntry` updates the account balance and inserts the
  ledger row in one transaction. A unique `ReferenceId` makes redelivered queue messages a no-op.
  Purchase-order status transitions are conditional, so concurrent approvals debit once.
- **Attribution.** Each row carries the source document and dimensions (vendor, product, category,
  employee, department, location, territory, store, channel, currency). Sales, purchase and work
  orders are enriched in SQL from the source document. USD amounts use `Sales.CurrencyRate`.
- **Product allocation.** Sales-order revenue and purchase-order payments are posted once per order,
  without a product. Product, subcategory and category breakdowns (and any breakdown filtered by them)
  split each such entry across its order lines by line value. Parts without a subcategory are grouped
  as "Unclassified parts" (ID `0`). In the ledger list, a product filter matches whole entries
  whose order contains that product.
- **Reset.** `POST /api/simulators/reset` does not touch the ledger; it is an append-only audit trail.

### Drill-downs

| Route (`/api/…`) | Purpose |
|---|---|
| `finance/overview` | Balances per currency, opening balance, inflows/outflows and net per category |
| `finance/cashflow?from&to&bucket` | Hour/day/week buckets with closing balance and net per category |
| `finance/breakdown/{dimension}?direction&category&from&to&top` | Dimensions: `category`, `sourceType`, `vendor`, `product`, `productCategory`, `productSubcategory`, `employee`, `department`, `location`, `territory`, `territoryGroup`, `store`, `channel`, `currency` |
| `finance/working-capital` | Cash, inventory at standard cost, paid-but-unreceived POs, unshipped orders with aging, order-to-cash and pay-to-receive hours |
| `finance/ledger`, `finance/ledger/{entryId}` | Searchable, attributed ledger entries |
| `finance/analytics/product-margins?sort=gross-profit\|revenue\|margin\|list-margin` | Revenue, cost and margin per product, including list prices below standard cost |
| `finance/analytics/promotions` | Discount given vs revenue per special offer |
| `finance/analytics/ship-methods` | Freight charged on sales vs freight paid on purchase orders |
| `finance/analytics/stores?sort=gross-profit\|revenue\|unshipped` | B2B store profitability, unshipped value and credit-hold status |
| `finance/analytics/payroll` | Department-level headcount, annualised pay and ledger payroll (no individual names) |

Analytics default to the period from the first simulator ledger entry to now; revenue excludes
rejected and cancelled orders. `top` is 1–100 (default 25). All GET routes are pure reads.

### Finance actions

One audited execution path (`FinanceActionService`) serves the UI, the AI Finance Manager's approved
proposals and its Fully Autonomous mode. Every action requires a reason.

| Route (`POST /api/…`) | Body | Guardrails |
|---|---|---|
| `finance/actions/list-price` | `{productId, newListPrice, reason}` | Sellable finished goods only; 0.5×–2× current price; closes and opens `ProductListPriceHistory` rows |
| `finance/actions/discontinue-product` | `{productId, reason}` | Sets `DiscontinuedDate`; storefront, checkout and simulators stop selling it |
| `finance/actions/promotion` | `{specialOfferId, newDiscountPct?, endNow, reason}` | Exactly one change; discount 0–50%; "No Discount" (ID 1) is protected |
| `finance/actions/store-credit-hold` | `{storeId, creditHold, reason}` | Held stores cannot place B2B orders (`store_credit_hold`) and are skipped by the shopping simulator |

### MCP tools

| Tool | Scope |
|---|---|
| `get_finance_overview`, `get_cash_flow`, `get_cash_breakdown`, `get_working_capital`, `search_cash_ledger`, `get_product_margins`, `get_promotion_performance`, `get_ship_method_costs`, `get_store_profitability`, `get_payroll_summary` | `finance.read` |
| `record_cash_adjustment`, `change_product_list_price`, `discontinue_product`, `adjust_promotion`, `set_store_credit_hold` | `finance.write` |

## Data & storage

| Store | Contents |
|---|---|
| `Finance.Account` | Balance and opening balance per currency |
| `Finance.CashLedger` | One row per cash event: amount (local and USD), balance after, category, source document, dimensions, unique `ReferenceId` |
| `Finance.StoreAccountStatus` | B2B store credit holds, with who set them and the originating proposal |
| `Finance.vCashLedgerDetail` | Ledger joined to vendor, product, employee, territory and store names |

Created by [`AdventureWorks-Finance-AI.sql`](../../../seed-job/sql/AdventureWorks-Finance-AI.sql),
which the seed job runs after the OOB load and date-shift.

## Events

`Finance.Account` is in Change Event Streaming, so every posting sends the generic
`{"event":"finance-changed"}` signal to the `finance` group; finance actions also send it. Signals
carry no amounts or identifiers. The Admin portal invalidates its finance queries.

## Security

Routes require `finance.read` / `finance.write`, held by `finance-admin` (Wendy) and
`executive-admin` (Ken). `it-admin` (Jean) and other admin roles do not have them, so the Admin
portal shows **Finance** greyed out and Functions/MCP return 403. Payroll analytics are aggregated by
department.

## Related code & docs

- `api-functions/Services/BankService.cs`, `FinanceReportingService.cs`, `FinanceAnalyticsService.cs`, `FinanceActionService.cs`, `api-functions/Functions/FinanceFunctions.cs`
- `api-mcp/AdventureWorks/Tools/FinanceMcpTools.cs`
- `app-admin/src/pages/FinancePage.tsx`
- [AI Finance Manager](ai-finance-manager.md) · [Reporting](reporting.md)
