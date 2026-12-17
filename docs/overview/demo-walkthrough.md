---
title: AdventureWorks demo walkthrough (15–30 minutes)
summary: Presenter walkthroughs for storefront shopping, the Business Management Portal, Manufacturing, Finance, People and governed executive reviews.
audience: [demo-presenter]
components: [app, app-admin, app-manufacturing, mcp-inspector, api-functions, api-mcp, manufacturing-agent, finance-agent, people-agent, executive-agent]
related: [../../QUICKSTART.md, feature-catalog.md, what-it-demonstrates.md, ../apps/storefront.md, ../apps/admin-portal.md, ../apps/manufacturing-portal.md]
---

# AdventureWorks demo walkthrough (15–30 minutes)

Choose two or three acts for a 15–30 minute tour. Start with the storefront for an
order-to-fulfilment story, or pair Manufacturing with People and Executive for a governed
agent collaboration story. Allow extra time for hosted agent runs and receiver decisions.

```mermaid
flowchart LR
    Prep["Prepare: deploy, seed, open three browser windows"] --> A1
    subgraph A1["Act 1: Storefront (shopper)"]
        S1["Browse and switch language"] --> S2["Semantic search"] --> S3["Help me choose"] --> S4["Guest cart"] --> S5["Sign up and check out"] --> S6["Receipt and AI chat"]
    end
    A1 --> A2
    subgraph A2["Act 2: Business Management Portal (Jean)"]
        D1["Dashboard and AI assistant"] --> D2["Orders and pipeline"] --> D3["Order Simulator"] --> D4["Reviews and promotions"] --> D5["Insights reports"] --> D6["System: MCP Inspector"] --> D7["Compare persona access"]
    end
    A2 --> A3
    subgraph A3["Act 3: Manufacturing portal (Peter)"]
        M1["Seven stages tour"] --> M2["Start a production run"] --> M3["Supply order"] --> M4["Warehouse"] --> M5["AI agent modes and proposals"]
    end
    A3 --> A4
    subgraph A4["Act 4: Finance (Wendy)"]
        F1["Cash position"] --> F2["Drill into cash flows"] --> F3["AI Finance Manager review"]
    end
    A4 --> A5["Act 5: People (Paula)"]
    A5 --> A6["Act 6: Governed review (Ken and department owners)"]
    A6 --> Live["Finale: live updates across all apps"]
```

## Before you start

1. Deploy with the [Quickstart](../../QUICKSTART.md) and wait until the storefront `/health` page
   reports the seed job as completed.
2. Print the URLs with `bash scripts/utilities/list-app-urls.sh`.
3. Open three browser windows: storefront, Business Management Portal and Manufacturing Portal.
   Load both employee portals before presenting: the first request can wait for a Container Apps replica.
4. Sign in to the Business Management Portal as **Jean** (`jean0@adventure-works.com`, it-admin) and to the
   manufacturing portal as **Peter** (`peter0@adventure-works.com`, manufacturing-engineer) using the
   click-to-fill demo identity on each login page.

## Act 1 — Storefront: the shopper (5–10 minutes)

| Step | Do this | Point out |
| --- | --- | --- |
| 1 | Open the home page, pick a category, open a product. | A 1990s sample database rendered as a modern React store; AI-generated product photos loaded by the seed job; data served by Data API builder GraphQL. |
| 2 | Switch the language (for example to Japanese or German) and the currency. | 23 locales with AI-translated product names and live currency conversion. |
| 3 | Search for something descriptive, such as "something light for long road rides". | Semantic vector search over embeddings stored in Azure SQL, not keyword matching. |
| 4 | Open **Help me choose** and answer the questions. | A Foundry agent calls MCP catalog tools to recommend real products. |
| 5 | Add two or three products to the cart without signing in; optionally add some to **Compare**. | Server-side guest cart keyed by a guest session token. |
| 6 | Choose **Sign up**, create an account and return to the cart. | The guest cart merges into the new account; sign-in uses the api-mcp OAuth server. |
| 7 | Check out and view the order confirmation, then **Account** → orders. | The order is written through Functions; a SQL change trigger starts the simulated order pipeline and generates a PDF receipt. |
| 8 | Open the AI chat and ask "Where is my latest order?" or for accessories for the bike you bought. | The chat agent calls MCP tools on the customer's behalf with a token limited to their own data, behind a Responsible AI policy. |

## Act 2 — Business Management Portal: the back office as Jean (5–10 minutes)

| Step | Do this | Point out |
| --- | --- | --- |
| 1 | Show the dashboard; ask the AI assistant "What are our top-selling products this month?" | Admin chat agent with read-only business MCP tools. |
| 2 | Open **Orders** and find the order placed in Act 1. | Pending orders advance according to the simulated pipeline. Eligible Shipped orders move to Delivered when an operator triggers delivery processing. |
| 3 | Open **Operations → Order Pipeline** and shorten the timings or promote pending orders. | Pipeline settings live in Table Storage and changes push to every open window. |
| 4 | Open **Sales → Order Simulator**, set a low rate (for example 2 orders/minute) and a 1-hour duration, then start it. | An AI order agent places realistic consumer and B2B orders; the simulator always stops automatically. |
| 5 | Open **Catalog → Reviews** and run AI analysis/approval on pending reviews. | Review analysis agent writes moderation replies. |
| 6 | Open **Sales → Promotions** and generate a promotion with the AI wizard; refine it with a follow-up prompt. | Multi-turn Foundry agent conversation. |
| 7 | Open **Insights → Reports** and **Product Profitability**. | Pre-aggregated SQL reporting through Functions, filtered by channel. |
| 8 | Open **System → MCP Inspector** (or press <kbd>Ctrl</kbd>+<kbd>K</kbd> and type "inspector"). | Sign in through OAuth and list the api-mcp tools, each with its own scope. |
| 9 | Compare the locked or unavailable Finance, People and Executive features. Sign out and choose **Wendy** on the login page for the Finance act. | The login picker explains each role; the signed-in header shows the selected role. A visible navigation item or direct URL does not grant API access. |

## Act 3 — Manufacturing portal: the factory as Peter (5–10 minutes)

| Step | Do this | Point out |
| --- | --- | --- |
| 1 | Walk the header tabs: Define, Engineer, Plan, Execute, Supply, Receive, Warehouse. | A full make-to-order flow on the AdventureWorks production schema. |
| 2 | **Define** → open a bike model's instructions. | AI-generated assembly instructions and SVG illustrations. |
| 3 | **Engineer** → open a BOM and its routing. | Bills of materials and work-center routings from the original data. |
| 4 | **Plan → Demand** or **Planning intelligence**: schedule a run for a product with open demand. | Feasibility checks explode the BOM and create sub-assembly work orders. |
| 5 | **Operations → Shop Floor**. | Operations progress live through work centers, with scrap and material shortages. |
| 6 | **Supply** → open a vendor, get a quote and place a purchase order. | Simulated vendor lead times; approval debits cash and receipt adds inventory. Wendy can inspect the ledger in **Finance**. |
| 7 | **Operations → Warehouse Floor**. | Simulated store, retrieve and supplier-receive operations; retrieving stock ships approved orders. The Business Management Portal's **Operations → Fulfilment Status** is the commerce-facing view. |
| 8 | **Admin → AI Agent**: set mode **Propose + Approve**, place an order in the storefront, then review any proposal. | The hosted agent reacts to new orders via MCP. A run can produce no proposal if no action is warranted. Show the run and its evidence even in that case. |

## Act 4 — Finance: "why are we in the red?" as Wendy (10 minutes)

Run the Order Simulator and let manufacturing and supply activity accumulate first, so that the
ledger has a story to tell. Sign out of the Business Management Portal and sign back in as **Wendy**
(`wendy0@adventure-works.com`, finance-admin).

| Step | Do this | Point out |
| --- | --- | --- |
| 1 | Open **Finance** (now enabled) and read the cash position and cash-flow chart. | Every simulator cash movement is posted once to an attributed SQL ledger, starting from a seeded opening balance. |
| 2 | Break outflows down by category, then Procurement by vendor and product category. | Purchase orders are paid when approved, while revenue only lands when orders ship. |
| 3 | Open working capital: paid-but-unreceived POs vs unshipped customer orders. | Much of the drop is timing (cash tied up in inventory and pipeline), not loss. |
| 4 | Open the analysis drill-downs: product margins (sort by list margin), promotions, ship methods, stores and payroll by department. | Structural causes: products listed below standard cost, generous promotions, expensive freight, unprofitable or slow-paying stores. |
| 5 | Fix one: raise a below-cost list price, end a promotion, or put a store on credit hold, giving a reason. | One audited action path; the storefront and simulators pick up the change immediately. |
| 6 | Open **AI Finance Manager**, choose **Guided**, then **Run financial review**. | A hosted agent investigates through MCP finance tools and proposes actions where supported by evidence. A Decision model triages proposals; eligible HR referrals follow [receiver-controlled hand-off policy](../features/people/governed-collaboration.md). |
| 7 | Approve one executable proposal and acknowledge one advisory item. | Approval executes the same audited action service; the agent never gets write tools outside Fully Autonomous mode. |

## Act 5 — People: staffing and timecards as Paula

1. Sign in as **Paula (Human Resources)**. Open **People → Staffing Plan** and choose
   a fortnight. Show a work-center or shift coverage gap, then compare the permitted
   coverage view in Peter's **Operations → Workforce**.
2. Open **People → Time & Attendance** to show the review process, and
   **People → Compensation** to explain why access to pay is separately scoped.
   Use aggregate views when presenting or recording; avoid employee-level records.
3. Open **People → AI HR Assistant**, choose **Read only** or **Propose for approval**,
   and request a review. Discuss the findings and any proposed roster or timecard action
   without approving it unless you intend to change the data. The agent cannot change pay.

## Act 6 — Executive: one approved question across departments

1. Sign in as **Ken (Executive)**. Open **Executive → AI Executive Advisor**, choose
   dates and request scoped evidence from Finance, People and Manufacturing. Use a
   business question such as “Which observed costs merit a closer review across these dates?”
   Use dates with enough activity to demonstrate a reconciled total, or intentionally choose
   a sparse period to demonstrate a partial result.
2. In **Executive → Business Reviews**, show the waiting state and authorize the
   scope. With receiver consent required, use **Executive → Agent Collaboration**
   as Wendy and Paula and **Intelligence → Business Reviews** as Peter to make the
   departmental decisions. Sign out before changing personas, or use separate browser profiles.
3. Return as Ken and watch the graph update. Point out the Responses-based Advisor,
   the Foundry-hosted A2A specialist and the Functions-owned approval gate. If a
   department refuses or data is missing, show the limitation rather than presenting
   an estimated or partial figure as a reconciled total.
4. Open **Executive → Recommendations** and explain that endorsement sends advice,
   not an operational write. After a department accepts a recommendation, show how
   Ken can save and recall a procedural lesson in **Organizational Memory**, without
   storing private records or the conversation transcript.

See the [business review guide](../features/executive/business-reviews.md) for role
boundaries and evidence requirements.

## Finale — live updates

Keep all three windows visible while the Order Simulator runs or while you place another
storefront order:

- New orders update the Business Management Portal dashboard without refreshing.
- Work orders, shop-floor operations, purchase orders and warehouse activity update in the
  manufacturing portal.

Every update is pushed by Azure Web PubSub after a server-side change; no page polls. See
[Real-time eventing](../architecture/realtime-eventing.md).

## Two short tours

For more clips that play directly in the guides, see the [Business Management Portal persona tours](../apps/admin-portal.md#recorded-tours)
and [Manufacturing Portal engineering and operations tours](../apps/manufacturing-portal.md#recorded-tours).

| Tour | Reproduce the recording |
| --- | --- |
| [Manufacturing Portal](../manufacturing-tour.webm) (40 seconds) | As Peter, open **Engineer**, find **Mountain-100 Silver, 38** and select **View Routing**. Compare the modes under **Admin → AI Agent** without changing them. In **Intelligence → Business Reviews**, read Manufacturing’s contribution to the review from Act 6. |
| [Business Management Portal](../business-tour.webm) (41 seconds) | As Ken, choose **Profitability** in **Executive → AI Executive Advisor**. Open the case prepared in Act 6 under **Business Reviews**, expand **Decision history**, then compare the departmental findings with the Advisor’s report. |

Both clips show the same review from different roles. The Manufacturing Agent's
order automation is off; Peter's findings come from a separately authorized A2A
consultation. Each department reported, but Finance and Manufacturing lacked
complete evidence for the selected dates. **Partial** describes the evidence,
not a missing approval. A different reporting window can produce a different result.

## Cost and clean-up notes

- **AI calls cost money.** Search, Help me choose, chat, content generation, the Order Simulator
  and the Manufacturing agent all call Foundry models. Use low simulator rates.
- **The Order Simulator auto-stops** after its configured duration (1–72 hours, default 24). Stop
  it explicitly when the demo ends, and set the Manufacturing agent back to **Off**.
- **Web PubSub Free tier** allows 20 concurrent connections and 20,000 messages per day; long
  high-rate simulations can exhaust it, after which apps show "live updates unavailable".
- **Idle cost continues** until you run `azd down --no-prompt`.
