---
title: Business Management Portal (admin app, React SPA on Azure Container Apps)
summary: Page-by-page guide to the AdventureWorks Business Management Portal (app-admin) for employees, covering its eight-section navigation, persona-based sign-in, commerce, operations, insights, Finance, People (HR), Executive business reviews and System pages, and its role-scoped OAuth sign-in and Web PubSub live updates.
audience: [developer, demo-presenter, ai-agent]
components: [app-admin, api, api-functions, api-mcp, mcp-inspector]
related:
  - ../architecture/identity-and-auth.md
  - ../architecture/realtime-eventing.md
  - ../features/functions-oauth/ROUTE_SCOPE_MATRIX.md
  - ../features/simulators/shopping-simulator.md
  - storefront.md
  - manufacturing-portal.md
  - mcp-inspector.md
---

# AdventureWorks Business Management Portal (`app-admin/`, React SPA on Azure Container Apps)

The **AdventureWorks Business Management Portal** (`app-admin/`) is where employees run the online shop and manage business operations. Staff manage the catalog, customers, orders and promotions, follow fulfilment, run reports, work in **Finance** and **People** (HR), participate in **Executive** reviews and monitor the system, subject to their role. Manufacturing, warehouse operations and the shop-floor workforce live in the [Manufacturing Portal](manufacturing-portal.md); **Fulfilment Status** here is a read-only warehouse summary. The portal is a React + TypeScript + Vite single-page application served from an **Azure Container App**.

## Purpose and audience

| Question | Answer |
|---|---|
| Who uses it | Employees with an internal admin role: `executive-admin`, `it-admin`, `finance-admin`, `hr-admin`, `sales-admin`, `marketing-admin`, `inventory-admin` or `operations-admin`. Every role sees the same navigation; pages its scopes do not allow are shown with a lock and a hint (for example **Finance** needs `finance.read`, so only `executive-admin` and `finance-admin` can open it; **People** needs `people.read`, so only `hr-admin` and `executive-admin` can). Customers cannot sign in. |
| What it demonstrates | Role-scoped OAuth tokens from a self-contained authorization server, DAB GraphQL and REST CRUD with role headers, AI content generation through Foundry agents (products, categories, customers, orders, promotions, reviews, emails), Durable Functions jobs, and push-driven page refreshes with Azure Web PubSub. |
| Hosting | Azure Container App `app-admin` (0.25 vCPU / 0.5 GiB, 0–3 replicas, external ingress on port 80). The image is built remotely in Azure Container Registry and serves `dist/` with `serve -s`. |
| Stack | React 18, TypeScript, Vite 5, React Router v6, React Query, shadcn/ui, `graphql-request`, `@azure/web-pubsub-client` and the Application Insights web SDK. |
| Demo personas | Seven seeded employees available in the login grid (see [Demo personas](#demo-personas)); there is no tile for the fallback `operations-admin` role. See [authenticated scripts](../testing/AZURE_AUTHENTICATED_SCRIPTS.md) for matching `--identity` names. |

## Recorded tours

- [Ken’s Executive Advisor tour](../../README.md#business-management-portal) starts at sign-in and opens a saved three-department review.
- [Sales, Marketing and Purchasing](../tours/commerce.md) shows Brian, David and Sheela working in different parts of the commerce portal.
- [Finance, People and IT](../tours/finance-people-it.md) shows Wendy, Paula and Jean in their role-scoped workspaces.

## Navigation

The header has one row of eight **sections**; the active section's pages appear beneath it. Below 1280 px the sections collapse into an accordion drawer. `src/navigation/navConfig.ts` drives the header, drawer, **Quick Find**, breadcrumbs, dashboard launchpad and route guards.

| Section | Pages (route) | Locked unless |
|---|---|---|
| **Catalog** | Products (`/products`, plus `/product/:id` and `/category/:id`), Categories, Reviews | — |
| **Sales** | Orders (`/orders`, `/orders/:id`), Customers (`/customers`, `/customers/:id`), B2B Stores, Promotions, Auto-Promotions ✨, Cart Recovery ✨ (`/stale-carts`), Generate Order ✨, Order Simulator ✨ (`/shopping-simulator`) | Orders, Cart Recovery and Generate Order: `orders.read`; Customers: `customers.read`; Auto-Promotions: `admin.write`; Order Simulator: `admin.write` to start or stop |
| **Operations** | Order Pipeline, Fulfilment Status (`/warehouse`) | Order Pipeline: `orders.read`; Fulfilment Status: `manufacturing.read` |
| **Insights** | Reports, Product Profitability, Loss Makers, Slow Movers, Customer Statistics, Inventory Transactions | Reports and profitability pages: `sales.read`; Customer Statistics: `customers.read`; Inventory Transactions: `inventory.read` |
| **Finance** | Finance (`/finance`; tabs are addressable with `?tab=`) | `finance.read` |
| **People** | Employees (`/people`, with an **Org chart** tab at `?tab=org-chart`), Departments & Shifts, Time & Attendance, Staffing Plan, Compensation, Recruiting, AI HR Assistant ✨ | `people.read`; Compensation: `people.pay.read` |
| **Executive** | Business Reviews (`/executive/reviews`), AI Executive Advisor ✨ (`/executive/advisor`), Recommendations (`/executive/recommendations`), Organizational Memory (`/executive/memory`), Agent Collaboration (`/executive/collaboration`) | Reviews and Recommendations: `executive.read`; Advisor: `executive.write`; Memory: `organization.memory.read`; Collaboration: `collaboration.read` |
| **System** | Monitoring, AI Quality ✨, Cultures, Currencies, MCP Inspector ↗, Data API Inspector ↗ | Monitoring and AI Quality: `monitoring.read` |

✨ marks AI-powered pages and ↗ external apps. Other navigation aids:

- **Locked items** stay visible, greyed out with a lock icon and a tooltip such as "Requires the Finance role", so every persona can see what the portal offers. A section whose pages are all locked is locked too.
- **Route guard.** Every route is wrapped in `NavGuard`, which applies the matched page's scope through `RequireScope`. Opening a locked page directly shows "{area} access required" with a **Sign in as {persona}** button. It signs out, preselects the specialist who owns that area (Brian for orders and customers, Sheela for stock and fulfilment, Wendy for Finance, Paula for People, Ken for Monitoring and AI Quality; otherwise Jean), and returns to the page after sign-in.
- **Quick Find** (header button, <kbd>Ctrl</kbd>/<kbd>⌘</kbd>+<kbd>K</kbd>) searches every page by name and keyword (People pages also match HR, staff, timesheet, rota, roster, payroll, salary, leave, PTO and org chart), lists the AI generators and actions such as "Ask the AI HR Assistant to plan next week's roster" (`/people/assistant?plan=next-week`, needs `people.write`), and falls back to a product search (`/search?q=`).
- **AI generators** have deep links that open their wizard: `/products?wizard=generate`, `/categories?wizard=generate`, `/customers?wizard=generate`, `/promotions?wizard=generate` and `/reviews?wizard=generate`. The dashboard and Quick Find list them.
- **Breadcrumbs** appear only on detail pages (Section › Page › record).
- The **user menu** shows the signed-in persona and **Role:**, links to the Customer Store and Manufacturing Portal, and **Sign out** (sign out, then pick another persona on the login page).
- The dashboard (`/`) is a launchpad: a welcome showing the persona's **Role:** and "Start here" shortcuts, the KPI tiles the role may read, an **Explore the portal** card per section, the AI generators, the AI agent chat and recent orders.
- The former `/utilities` hub has been retired; the route redirects to the dashboard.

## Demo personas

The login page shows a compact persona grid. Choosing a persona fills in its email and the shared demo password and shows what it can do; `/login?persona={role}` preselects one. The login grid has seven tiles (four columns from the `md` breakpoint, two on small screens). The seed job sets all seven passwords.

| Persona | Job title | Role | What the demo shows |
|---|---|---|---|
| Ken Sánchez (`ken0@`) | Chief Executive Officer | `executive-admin` | Leads and endorses Executive reviews, manages curated memory and can operate Finance and Monitoring; People and Compensation are read-only, with no manufacturing write access |
| Jean Trenary (`jean0@`) | Information Services Manager | `it-admin` | Runs the online shop; Agent Collaboration shows sanitized diagnostics only. Finance, People, Monitoring and AI Quality are locked |
| Wendy Kahn (`wendy0@`) | Finance Manager | `finance-admin` | Cash ledger, AI Finance Manager and Finance's Agent Collaboration inbox; read-only outside Finance and collaboration |
| Paula Barreto de Mattos (`paula0@`) | Human Resources Manager | `hr-admin` (**Human Resources**) | People workflows, AI HR Assistant and People's Agent Collaboration inbox; no orders or finance access |
| Brian Welcker (`brian3@`) | Vice President of Sales | `sales-admin` | Orders, customers, B2B stores and sales reports; no catalog edits or AI generation |
| David Bradley (`david0@`) | Marketing Manager | `marketing-admin` | Promotions, catalog content and the AI generators; order data is locked |
| Sheela Word (`sheela0@`) | Purchasing Manager | `inventory-admin` | Stock movements and fulfilment status; sales and customer data are locked |

## Sign-in and roles

The portal uses OAuth 2.0 authorization code with PKCE against api-mcp. The login page posts credentials to `{api-mcp}/login`; the server continues to `/authorize` and redirects back to `/oauth/callback` with a code. The authorization server derives the role from the employee's current department, not the selected tile: Sales, Marketing, Purchasing/Shipping, HR, Finance, Information Services and Executive map to the specialist roles above; departments 7 and 8 map to `manufacturing-engineer` in the separate `manufacturing` category; unmapped employees receive `operations-admin`. Use only the seeded test accounts for the persona walkthrough.

| Item | Value |
|---|---|
| OAuth client | `adventureworks-admin` (trusted first-party, so no consent screen) |
| Allowed user category | `employee` |
| Scopes requested | See `DAB_ADMIN_REQUESTED_SCOPES` in `app-admin/src/services/dabAuth.ts`, including commerce, operations, Finance, People, Monitoring, Executive, collaboration and organizational memory. The server narrows the request to role grants. |
| Tokens held | DAB, Functions and MCP audience tokens; the first is from the code exchange and the others come from a refresh-token resource switch. Stored in `localStorage` (`dab_oauth_token`, `fn_oauth_token`, `mcp_oauth_token`) and refreshed 60 seconds before expiry. |
| Request headers | Every DAB call (the GraphQL client and REST calls) goes through `dabFetch`, which adds `Authorization` and `X-MS-API-ROLE` (the first `roles` claim) and retries once after a forced token refresh on HTTP 401 or `AUTH_NOT_AUTHENTICATED`. A fetch interceptor adds the Functions token to calls to the Functions base URL. |
| Wrong category | Sign-in is refused with "This portal is restricted to AdventureWorks administrators." |
| Redirect URIs | Registered on api-mcp by `scripts/hooks/postdeploy.sh` from `APP_ADMIN_URL` |

```mermaid
sequenceDiagram
    autonumber
    participant B as "Business Management Portal (browser)"
    participant M as "api-mcp OAuth server"
    participant D as "DAB"
    participant F as "Azure Functions"
    B->>M: "Hidden form POST /login (email, password, returnUrl=/authorize?client_id=adventureworks-admin&code_challenge=...)"
    M->>M: "Verify password, check employee category, map department to role"
    M-->>B: "302 /oauth/callback?code=..."
    B->>M: "POST /token (code, code_verifier, resource=dab)"
    M-->>B: "DAB token (role-narrowed scopes) + refresh token"
    B->>M: "POST /token (refresh_token, resource=functions and resource=mcp)"
    M-->>B: "Functions and MCP tokens"
    B->>D: "GraphQL / REST with X-MS-API-ROLE: executive-admin"
    B->>F: "/api/... with Bearer Functions token"
```

**Role derivation and effective permissions.** Pages remain visible in navigation, but route guards block pages without the required scope. The server independently authorizes each API call. The UI reads the DAB token's `scope` claim (`useCan` / `<Can>` in `src/lib/permissions.ts`) to hide or disable actions whose Functions route needs a scope the role lacks:

| Scope | Gated actions |
|---|---|
| `admin.write` | AI generation and translation (products, variations, categories, customers, orders, promotions, reviews, emails), category create/delete, review AI analysis, AI replies and analyze-and-approve-all, receipt generation, store orders, exchange-rate refresh, auto-promotion settings, shopping-simulator controls |
| `orders.write` | Order status actions (begin processing, ship, cancel) and order-pipeline settings and promotion |
| `admin.write` (DAB) | Review approve/reply/delete, product save/delete and photo delete, list-price edits, clearance promotions and retire on the profitability pages, promotion create/edit/delete and product assignment, cultures and localizations |
| `people.write` | Timecard approve/reject/correct and **Approve clean**, time-off decisions, roster assignments and publishing, transfers, AI HR Assistant settings, runs and proposal decisions (Ken sees these disabled) |
| `people.pay.write` | Creating and approving payroll runs and approving `pay_adjustment` proposals (hidden for Ken) |
| `customers.write` | Customer address add/edit/delete, setting a password directly, sending a password reset, and the contact, email and payment-method panels (DAB) |
| `executive.write`, `executive.approve`, `organization.memory.manage` | Create or follow up on a review, authorize or endorse eligible work, and approve or forget curated lessons, respectively. Case state and actor checks also apply. |

DAB authorizes entity operations by the configured role, not by the OAuth scope used for UI gating ([DAB entities](../reference/dab-entities.md#roles)). `inventory-admin` and `finance-admin` are read-only through DAB. Finance changes to prices, products, promotions and store credit go through the reason-required Functions actions. DAB and Functions remain authoritative.

| Department | Role | Notable scopes |
|---|---|---|
| 16 Executive | `executive-admin` | Owns Executive reviews and memory; broad commerce, finance and monitoring access. No `manufacturing.write`, `people.write`, `people.pay.write` or `collaboration.diagnostics` |
| 11 Information Services | `it-admin` | Broad commerce administration and sanitized collaboration diagnostics; no `finance.*`, `people.*`, `executive.*`, `monitoring.*` or `mcp.admin` |
| 10 Finance | `finance-admin` | `finance.read` and `finance.write`, Finance collaboration, and product, sales, customer, order, inventory, manufacturing and admin reads |
| 9 Human Resources | `hr-admin` | `people.read`, `people.write`, `people.pay.read` and `people.pay.write`, People collaboration, and product and admin reads; no sales, order, customer or finance scopes |
| 4 Marketing | `marketing-admin` | `admin.write` (AI generation, promotions, simulator) and customer access; no `orders.read` |
| 3 Sales | `sales-admin` | Sales, customer and order reads plus `customers.write`; no `inventory.read`, `admin.write` or `orders.write` |
| 5 Purchasing, 15 Shipping and Receiving | `inventory-admin` | Read-mostly: `products.read`, `inventory.read`, `manufacturing.read` (warehouse page) and `admin.read` |
| Any other department (except 7 and 8) | `operations-admin` | Sales, customer, order and inventory reads plus `customers.write`; no `admin.write` |

Departments 7 (Production) and 8 (Production Control) map to `manufacturing-engineer`. That role is in the manufacturing category, so it cannot sign in here; it uses the [manufacturing portal](manufacturing-portal.md).

Authoritative tables: [Functions route scope matrix](../features/functions-oauth/ROUTE_SCOPE_MATRIX.md), [MCP tool scope matrix](../features/mcp-oauth/TOOL_SCOPE_MATRIX.md), [DAB entities](../reference/dab-entities.md), [identity and auth](../architecture/identity-and-auth.md).

## Page-by-page tour

The `App.tsx` route table has **40 routes plus a catch-all**: `/login` and `/oauth/callback` are public, `/utilities` redirects to `/`, and the others are wrapped in `RequireAuth` and `NavGuard`. "Live" lists the Web PubSub groups that refresh the page.

### Dashboard and catalog

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/` | Dashboard launchpad: persona welcome with "Start here" shortcuts, KPI cards the role may read (products, customers, orders, reviews to moderate), an **Explore the portal** card per section with locked pages marked, AI generator shortcuts, the 5 most recent orders (with `orders.read`) and the **AI agent chat**. The chat answers operational questions with MCP tools and keeps conversations in the browser. This is the only page with the chat. | Functions `GET /api/reporting/dashboard-counts`; DAB GraphQL `salesOrderHeaders`; `POST /api/agent/chat` (MCP-audience token, `isAdmin: true`), `GET /api/agent/status` | `orders`, `warehouse`, `shopping-simulator` |
| `/products` | Catalog browser by category and subcategory with product counts. Create products, product models and variations, or use the AI **Generate products** wizard. | DAB GraphQL and mutations (`createProduct`, `createProductModel`, descriptions, photos); Functions `POST /api/products/generate-content`, `POST /api/TranslateProductDescriptions_HttpStart` | — |
| `/product/:productId` | Product editor: details, price, inventory, photos, localized descriptions, special offers, reviews and transaction history. AI actions: regenerate content, translate descriptions, generate images and generate verified reviews. | DAB GraphQL/REST (product entities, `ProductReview`, `transactionHistories`); Functions `POST /api/products/{id}/generate-images`, `GET /api/products/{id}/eligible-reviewer-count`, `POST /api/generate-verified-reviews/start` | `warehouse`, `reviews` |
| `/categories` | Category and subcategory management, including AI-generated categories and translated names. | Functions `POST /api/CreateCategory`, `CreateSubcategory`, `DeleteCategory`, `DeleteSubcategory`, `GenerateCategoryWithAI`, `TranslateCategoryName`, `GetSubcategoryProductCount`; DAB GraphQL lists | — |
| `/category/:categoryId` | Products in one category with photos and a reviews summary, plus a guided delete. | DAB GraphQL and mutations | — |
| `/search` | Product search over the catalog, filtered in the browser (opened from Quick Find). | DAB GraphQL products, categories, subcategories | — |
| `/cultures` | Languages and localization coverage: add cultures and edit product names and descriptions per culture. | DAB GraphQL (`cultures`, `productDescriptions`, `productNames`, `productModelProductDescriptionCultures`) | `utilities` |
| `/currencies` | Currencies and exchange rates, with a refresh action. | DAB GraphQL `currencies`, `currencyRates`; Functions `POST /api/exchange-rates/refresh` | — |

### Customers, orders and stores

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/customers` | Customer list with total spend, filters and sorting. Generate a customer with AI, or write and send AI-generated emails to one or many customers. | DAB GraphQL `customers`, `people`, `emailAddresses`, `salesOrderHeaders`; Functions `GET /api/person-addresses`, `POST /api/customers/generate-with-ai`, `POST /api/email/generate-ai-content`, `POST /api/persons/{id}/send-email` | `orders`, `shopping-simulator` |
| `/customers/:customerId` | Customer profile: names, email addresses, phones, addresses, payment methods, orders, and a password reset or set. | DAB GraphQL/REST (`Person`, `PersonPhone`, `BusinessEntityAddress`, `PersonCreditCard`); Functions `/api/addresses`, `POST /api/password/reset/admin-request`, `POST /api/password` | `orders` |
| `/customer-stats` | Aggregate customer statistics: totals, country and region breakdowns, monthly revenue. | Functions `GET /api/customer-stats`, `/customer-country-breakdown`, `/customer-region-breakdown`, `/customer-monthly-revenue` | `orders`, `shopping-simulator` |
| `/orders` | Order list with date filters and status filters (Processing, Pending, Shipped, Cancelled, Delivered, Rejected). Pending covers Approved (2) and Backordered (3); Rejected (4) has its own filter. Generate missing PDF receipts in bulk. | DAB GraphQL `salesOrderHeaders`; Functions `POST /api/GenerateOrderReceipts_HttpStart`, `POST /api/orders/generate-missing-receipts` | `orders`, `shopping-simulator` |
| `/orders/:orderId` | Order detail with lines and addresses. Actions: begin processing, ship, cancel (In process, Approved or Backordered only; the server returns 409 otherwise), download or email the receipt. | DAB GraphQL; Functions `POST /api/orders/begin-processing-order`, `POST /api/orders/{id}/ship`, `POST /api/orders/{id}/cancel`, `GET /api/orders/{id}/receipt-status`, `GET /api/orders/{id}/receipt`, `POST /api/orders/generate-and-send-receipt` | `orders` |
| `/order-pipeline` | Order pipeline settings: minutes from processing to approved and hours from approved to shipped, live counts per status, and buttons to promote pending or approved orders now. | Functions `GET/PUT /api/orders/pipeline/config`, `GET /api/orders/pipeline/status`, `POST /api/orders/pipeline/promote-pending`, `POST /api/orders/pipeline/promote-approved` | `orders` |
| `/generate-order` | AI order generator: create one realistic order (with refinement) or queue a bulk batch. | Functions `POST /api/GenerateOrderWithAI`, `POST /api/GenerateOrdersBulk` | — |
| `/stores` | B2B stores: store list, territories, store order history, and **Place store order** for a reseller. | Functions `GET /api/stores`, `/api/stores/{id}`, `/api/stores/{id}/orders`, `/api/store-territories`, `/api/orders/{id}/lines`, `/api/store-products`, `/api/product-catalog`, `POST /api/store-orders` | `orders` |
| `/stale-carts` | Abandoned shopping carts grouped by customer, with an AI cart-recovery analysis and a recovery campaign simulator. | DAB GraphQL; Functions `POST /api/carts/analyze-recovery` | `orders` |

### Reviews and promotions

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/reviews` | Review moderation queue: approve, reject, reply, delete, run AI analysis on a batch, or start **analyze and approve all** as a background job with progress. The **Generate verified reviews** wizard opens from the toolbar or `?wizard=generate`. Filters include **Held for review** and **Rejected** for reviews the Azure OpenAI Decisions gate did not approve, with its reason and confidence. | DAB GraphQL `productReviews`, `productReviewReplies`; DAB REST `ProductReview`, `ProductReviewReply`; Functions `POST /api/reviews/analyze-batch`, `POST /api/reviews/moderation/start-analyze-approve-all`, `GET /api/reviews/moderation/status` | `reviews` |
| `/promotions` | Special offers and the products assigned to them. The AI **Generate promotion** wizard supports multi-turn refinement, and promotions can be translated. | DAB GraphQL `specialOffers`, `specialOfferProducts`; Functions `POST /api/GeneratePromotion`, `POST /api/TranslatePromotion` | `promotions` |
| `/auto-promotions` | Settings for automatic promotions created after a number of consumer or store orders, with counters that can be reset. | Functions `GET/PUT /api/auto-promotion/config`, `POST /api/auto-promotion/reset-counters` | `promotions`, `orders` |

### Finance (finance.read)

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/finance` | Cash position, cash-flow chart, breakdowns by any dimension, working capital and a searchable attributed ledger; **Analysis** drill-downs for product margins, promotions, ship methods, stores and payroll by department, with reason-required actions (change list price, discontinue product, adjust/end promotion, store credit hold) for `finance.write`; and the **AI Finance Manager** tab (mode, cash-floor/runway trigger, manual review, run history with steps, evidence and cost, and proposals). | Functions `/api/finance/*`, `/api/finance/agent-*`, `/api/finance/proposals*` | `finance`, `finance-agent` |

See [cash ledger and finance drill-downs](../features/finance/cash-ledger.md) and [AI Finance Manager](../features/finance/ai-finance-manager.md).

### People (people.read)

All People pages show loading skeletons and refresh only from the `people` and `people-agent` Web PubSub groups. Without `people.write` (Ken), write actions are visible but disabled with the reason.

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/people` | **Employees**: KPI strip (headcount, hires and leavers, open timecard exceptions, pending time off, coverage gaps, overtime), a searchable directory filtered by department, shift, pay type and former employees, and a profile drawer (`?employee={id}`) with history, leave balances, qualifications, recent timecards and upcoming roster. The **Pay** tab needs `people.pay.read`; the **Sensitive** card (national ID masked) appears only when the API returns it (`people.write`). The **Org chart** tab (`?tab=org-chart`) is a collapsible tree with span-of-control badges. | Functions `GET /api/people/overview`, `/api/people/employees`, `/api/people/employees/{id}`, `/api/people/employees/{id}/pay-history`, `/api/people/org-chart` | `people` |
| `/people/departments` | **Departments & Shifts**: shift times and a department × shift headcount matrix, with a **Transfer** dialog (`people.write`). | Functions `GET /api/people/departments`, `POST /api/people/employees/{id}/assignment` | `people` |
| `/people/time` | **Time & Attendance**. *Timecards*: pay-period selector, status filter, exception chips, summary, **Approve clean** and per-row approve/reject/correct with a reason. *Time off*: a two-week calendar and the request list with the balance after approval and roster conflicts; approving without enough balance shows "Not enough balance" (409). | Functions `GET /api/people/timecards`, `POST /api/people/timecards/{id}/decision`, `POST /api/people/timecards/approve-clean`, `GET`/`POST /api/people/time-off`, `POST /api/people/time-off/{id}/decision` | `people` |
| `/people/staffing` | **Staffing Plan**: a two-week roster grid (department/location × shift × day) whose cells show rostered/required, drafts and availability, coloured gap/ok/over. The assign dialog lists eligible candidates and the reasons others are ineligible. Draft assignments are published with **Publish** (summary of AI and human drafts). **Ask AI HR Assistant to fill gaps** starts a `weekly-roster` run. | Functions `GET /api/people/roster`, `/api/people/staffing/coverage`, `/api/people/staffing/candidates`, `POST /api/people/roster/assignments`, `POST /api/people/roster/publish`, `POST /api/people/agent-runs` | `people`, `people-agent` |
| `/people/compensation` | **Compensation** (`people.pay.read`): pay bands (groups under five show "—"), department pay mix, recent changes, pay equity by department, shift and tenure only, payroll reconciliation and **Payroll runs** (view lines; create and **Approve & post** need `people.pay.write`, so Ken sees no approve buttons). | Functions `GET /api/people/compensation/summary`, `GET`/`POST /api/people/payroll/runs`, `GET /api/people/payroll/runs/{id}`, `POST /api/people/payroll/runs/{id}/approve` | `people` |
| `/people/recruiting` | **Recruiting**: job-candidate cards parsed from résumés and a read-only detail drawer with the employment history. | Functions `GET /api/people/recruiting/candidates`, `/api/people/recruiting/candidates/{id}` | — |
| `/people/assistant` | **AI HR Assistant**: mode (read only, propose for approval, fully autonomous), triggers, thresholds and **Accept hand-offs from the AI Finance Manager**; **Run now** (free-text or a weekly roster, prefilled by `?plan=next-week`); runs with live steps (`?run={id}` opens one); proposals with approve/reject (`pay_adjustment` needs `people.pay.write`) and **Send to AI Finance Manager**; and hand-offs in from Finance and Manufacturing and out to Finance. | Functions `GET`/`PUT /api/people/agent-config`, `GET`/`POST /api/people/agent-runs`, `GET /api/people/agent-runs/{id}`, `/api/people/agent-queue-status`, `DELETE /api/people/agent-queue`, `/api/people/proposals`, `POST /api/people/proposals/{id}/approve`, `/reject`, `/handoff`, `GET /api/people/handoffs` | `people-agent` |

In the **AI Finance Manager**, a proposal handed off to `hr-agent` shows **Send to AI HR Assistant** (`finance.write`, `POST /api/finance/proposals/{id}/handoff`) or, once sent, a link to the HR run; finance runs started by the AI HR Assistant carry a **From HR** badge.

### Reports and operations

| Route | What the admin sees and does | Backend calls | Live |
|---|---|---|---|
| `/reports` | Sales reports: revenue by category and territory, monthly trend, top products, orders by status, inventory by category. A channel selector switches between all orders, e-shop and B2B. | Functions `GET /api/reporting/*` (`revenue-by-category`, `monthly-trend`, `top-products`, `orders-by-status`, `revenue-by-territory`, `inventory-by-category`) | `orders`, `promotions`, `warehouse` |
| `/product-profitability` | Margins by product and category, discount impact, and a per-product drill-down with sales trends. | Functions `GET /api/reporting/product-profitability`, `profitability-by-category`, `discount-impact`, `product-profitability-detail`, `sales-trends` | `orders`, `promotions` |
| `/loss-makers` | Products with the lowest margins, with actions to change the price, discontinue, or create a clearance promotion. | Functions `GET /api/reporting/product-profitability?sortAsc=true`; DAB `updateProduct` | `orders`, `promotions` |
| `/slow-movers` | Products that sell below a threshold, with the same actions. | Functions `GET /api/reporting/slow-movers` | `orders`, `promotions` |
| `/inventory-transactions` | Inventory transaction history, with a switch to the archive table. | DAB GraphQL `transactionHistories`, `transactionHistoryArchives` | `warehouse` |
| `/warehouse` | **Fulfilment Status**: active order picks, queue depth, units picked today, restocks in progress, a queue-depth chart, order picks in progress (by order number) and today's throughput. Worker names, shifts, pay and damage events stay in the [Manufacturing Portal](manufacturing-portal.md), which the page links to. | Functions `GET /api/warehouse/status`, `/api/warehouse/active` | `warehouse` |
| `/shopping-simulator` | Start or stop the AI Order Simulator. Sliders set the rate (1–60 orders per minute), duration (1–72 hours, default 24), store share and consumer mix, and a results feed shows each generated order. | Functions `GET /api/shopping-simulator/status`, `POST /start`, `POST /stop`, `POST /clear-queue`, `GET /results` | `shopping-simulator` |
| `/monitoring` | Executive-admin only (`monitoring.read`; capture start/stop needs `monitoring.write`). Application monitoring panels for services, browser experience, agents and tools, background workflows, queues, resources and ingestion, plus recent trace samples and a trace timeline. | Functions `GET /api/monitoring/summary`, `GET /api/monitoring/traces/{traceId}`, `GET`/`POST /api/monitoring/capture`, `DELETE /api/monitoring/capture/{id}` | `manufacturing-agent`, `manufacturing-ops`, `orders`, `warehouse`, `supply-chain`, `finance`, `shopping-simulator`, `utilities` |
| `/ai-quality` | Executive-admin only (`monitoring.read`). Latest Foundry evaluation pass rate per AI target, red-team attack defence rate, recent runs with Foundry report links and per-item grader scores. Scores only; no prompts or responses. See [AI quality testing](../testing/ai-quality.md). | Functions `GET /api/ai-quality/runs`, `GET /api/ai-quality/evals/{evalId}/runs/{runId}` | — (changes only when an evaluation script runs) |
| `/utilities` | Retired hub; redirects to `/`. Its links now live in the navigation, Quick Find and the dashboard. | — | — |
| `/login`, `/oauth/callback` | Sign-in form with the demo persona picker, and the PKCE code exchange. | api-mcp `/login`, `/authorize`, `/token` | — |
| `*` | Not Found page. | — | — |

## Data access summary

| Backend | Used for |
|---|---|
| **DAB GraphQL** (`API_URL`) | Most reads (catalog, customers, orders, reviews, offers, cultures, currencies, transactions) and CRUD mutations, sent with the admin role header. |
| **DAB REST** (`API_URL` with `/graphql` replaced by `/api`) | Review approval and replies, phones, business-entity addresses, payment-method deletes, country/state lookups, sent through `dabFetch` with the same token and role header. |
| **Azure Functions** (`API_FUNCTIONS_URL`) | Reporting, AI generation, orders and receipts, stores, review moderation jobs, warehouse, simulator, pipeline, exchange rates, addresses (`Person.Address` is not in DAB) and Web PubSub negotiation. |
| **api-mcp** (`API_MCP_URL`) | OAuth only. MCP tools are used by the dashboard AI chat through Functions, and interactively through the [MCP Inspector](mcp-inspector.md). |

## Live updates (Web PubSub)

`useRealTimeUpdates` is mounted at the app root. It negotiates with `GET /api/webpubsub/negotiate` using the Functions token and handles **thirteen groups**. For each event it invalidates React Query keys and dispatches a `webpubsub` DOM event so that pages showing job status can re-read it.

| Group | Server grant (scope) | Refreshes |
|---|---|---|
| `orders` | `orders.read` or `manufacturing.read` | Orders, order lines, receipt status, stores, carts, reporting, customer stats, dashboard |
| `warehouse` | `inventory.read` or `manufacturing.read` | Inventory, transaction history, inventory report, dashboard, warehouse page |
| `shopping-simulator` | `admin.read` or `manufacturing.read` | Orders, customers, customer stats, dashboard, simulator page |
| `reviews` | `admin.read` | Reviews, moderation job status, verified-reviews wizard |
| `promotions` | `admin.read` | Special offers, reporting, auto-promotion counters |
| `utilities` | `admin.read` | Localization data |
| `finance` | `finance.read` | Finance overview, cash flow, breakdowns, working capital, ledger and analytics |
| `finance-agent` | `finance.read` | AI Finance Manager config, runs, proposals and queue status |
| `people` | `people.read` | All `['people', …]` queries: overview, directory, profiles, org chart, timecards, time off, roster, coverage, compensation and payroll |
| `people-agent` | `people.read` | All `['people-agent', …]` queries: AI HR Assistant config, runs, queue, proposals and hand-offs |
| `manufacturing-agent`, `manufacturing-ops`, `supply-chain` | `manufacturing.read` (`supply-chain` also `inventory.read`) | Monitoring page re-read (no React Query keys) |

The server chooses the groups for the token, so each role only receives the groups its scopes allow. For example, a `sales-admin` does not receive `warehouse` events. Status pages use `useLiveUpdates`, which:

- registers its listener before the first read;
- batches events in a fixed 250 ms window;
- runs one read at a time and keeps a follow-up when an event arrives mid-read;
- re-reads after a reconnect or when the window regains focus.

There is no polling. If the connection fails, a **Live updates unavailable** notice appears. See [real-time eventing](../architecture/realtime-eventing.md) and the [Web PubSub event reference](../reference/webpubsub-events.md).

## Runtime configuration

At container start, `app-admin/docker-entrypoint.sh` writes `/app/dist/config.js` (`window.APP_CONFIG`) from the Container App's environment variables, so the same image works in any environment. Values resolve in the order `APP_CONFIG`, then `VITE_*`, then localhost defaults.

| Key | Purpose |
|---|---|
| `API_URL` | DAB GraphQL endpoint; the REST base and DAB MCP URL are derived from it |
| `API_FUNCTIONS_URL` | Azure Functions base URL |
| `API_MCP_URL` | api-mcp base URL (OAuth) |
| `APPINSIGHTS_CONNECTIONSTRING` | Browser telemetry |
| `APP_URL` | Storefront link |
| `APP_MANUFACTURING_URL` | Manufacturing portal link |
| `MCP_INSPECTOR_URL` | Base URL for the System › MCP Inspector and Data API Inspector links |
| `WEB_PUBSUB_HOST_NAME` | Informational; the connection URL comes from negotiation |

See the [environment variables reference](../reference/environment-variables.md).

## Telemetry

The app uses the Application Insights web SDK with the cloud role name **`app-admin`**. It tracks routes automatically and correlates requests to the GraphQL, Functions and MCP hosts. See [monitoring](../operations/monitoring.md).

## Building and deploying

```bash
cd app-admin
npm ci
npx tsc --noEmit -p tsconfig.app.json   # type-check
npm run build           # production bundle in dist/
```

The portal runs only in Azure. Deploy changes with `azd deploy app-admin --no-prompt` and test at `APP_ADMIN_URL`. See [deployment](../operations/deployment.md). api-mcp's `http://localhost:5174/oauth/callback` registration is a loopback callback for [`azure-auth.py`](../testing/AZURE_AUTHENTICATED_SCRIPTS.md), not a dev server.

## Tests

Run `npm test` (Vitest with jsdom) and `npm run lint` in `app-admin/`. The Vitest suite checks that `dabFetch` attaches the bearer token and role header and retries after a refresh, that the DAB REST hooks and GraphQL client use it, and that scope gating hides or disables controls. The cross-frontend regression `node --experimental-vm-modules --test tests/scripts/test-live-updates.mjs` covers its live-update batching and its no-polling rule. To check the APIs behind the pages, use the scripted calls in [authenticated scripts](../testing/AZURE_AUTHENTICATED_SCRIPTS.md), for example:

```bash
python3 scripts/utilities/azure-auth.py request \
  --identity admin --resource functions --path /api/reporting/dashboard-counts
```

See [testing strategy](../testing/testing-strategy.md).

## Limits and scope

- The Business Management Portal has no `/health` page. Use the storefront's `/health` page or the Functions readiness endpoint ([HEALTH_DIAGNOSTICS](../features/monitoring/HEALTH_DIAGNOSTICS.md)).
- Some background utilities have no admin UI and are started through their Functions routes instead: embedding generation, language-file translation, transaction archiving and delivery-window settings. See [Functions routes](../reference/functions-routes.md).
- The order-pipeline page edits the processing and shipping delays. Delivery windows (shipped → delivered) are configured through the API.
- AI actions call Foundry models, so each one has a cost. The Order Simulator always stops after its configured duration.

## Related feature docs

| Topic | Doc |
|---|---|
| Catalog and categories | [catalog-and-browsing](../features/commerce/catalog-and-browsing.md) |
| Orders and pipeline | [order-lifecycle](../features/commerce/order-lifecycle.md) |
| Receipts | [receipts](../features/commerce/receipts.md) |
| Reviews and moderation | [product-reviews](../features/reviews/product-reviews.md) |
| Promotions and auto-promotions | [promotions](../features/promotions/promotions.md) |
| AI content generation | [ai-content-generation](../features/ai/ai-content-generation.md) |
| AI chat | [ai-chat](../features/ai/ai-chat.md), [foundry-agents](../features/ai/foundry-agents.md) |
| Reporting | [reporting](../features/finance/reporting.md) |
| People (HR) | [people](../features/people/README.md), [AI HR Assistant](../features/people/ai-hr-assistant.md), [privacy](../features/people/privacy.md) |
| Executive | [Business reviews](../features/executive/business-reviews.md) |
| Warehouse simulation | [warehouse-operations](../features/warehouse/warehouse-operations.md) |
| Order Simulator | [shopping-simulator](../features/simulators/shopping-simulator.md) |
| Localization | [localization](../features/i18n/localization.md) |
| MCP Inspector | [mcp-inspector](mcp-inspector.md) |
| Functions authorization | [Functions OAuth](../features/functions-oauth/README.md) |

Key code:

- `app-admin/src/App.tsx`: routes
- `app-admin/src/services/dabAuth.ts`: sign-in
- `app-admin/src/hooks/useRealTimeUpdates.ts` and `app-admin/src/hooks/useLiveUpdates.ts`: live updates
- `app-admin/src/lib/utils.ts`: runtime config
