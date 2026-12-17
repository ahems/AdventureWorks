---
title: Business Management Portal app (app-admin/) — React SPA on Azure Container Apps
summary: Build, configure and deploy the AdventureWorks Business Management Portal, with links to the navigation and role guide.
audience: [developer, ai-agent]
components: [app-admin]
related: [docs/apps/admin-portal.md, docs/architecture/realtime-eventing.md, docs/operations/deployment.md]
---

# AdventureWorks Business Management Portal (`app-admin/`)

The **Business Management Portal** is where AdventureWorks employees run the online shop
and the non-manufacturing business: catalog, reviews, customers, orders, B2B stores,
promotions, cart recovery, order fulfilment, reports, finance (cash ledger, drill-downs
and the AI Finance Manager), People workflows and system monitoring. Navigation has eight sections
(Catalog, Sales, Operations, Insights, Finance, People, Executive, System) defined in `src/navigation/navConfig.ts`.
Sign-in requires the `employee` category (api-mcp OAuth, authorization code + PKCE);
manufacturing engineers use their own portal. The seven seeded persona tiles fill credentials
for testing, not permissions: api-mcp maps the employee's department to a role. For the feature tour, see
**[docs/apps/admin-portal.md](../docs/apps/admin-portal.md)**.

**Executive** opens Business Reviews for Ken, including the AI Executive Advisor,
recommendations, measured outcomes and curated organizational memory. Agent Collaboration
opens the decision inbox for Ken, Wendy and Paula, and sanitized diagnostics only for Jean.
Receiver policies govern new review requests, not existing hand-offs. The portal reads
`/api/business-reviews` and invalidates the signed-in user's query on generic
`business-reviews` notifications. The optional 5% cost sensitivity is a local hypothetical
calculation, not an MCP invocation or a measured result. Endorsements do not execute
business changes. Curated lessons need a completed executive review with accepted cost
evidence and cannot reuse a previously approved source.

**Tech and hosting:** React 18.3, TypeScript, Vite, Tailwind CSS, shadcn/ui, TanStack
Query and Recharts, packaged as a container (remote ACR build) and hosted on
**Azure Container Apps** with scale-to-zero (azd service `app-admin`).

## Key folders

| Path | Contents |
|---|---|
| `src/pages/` | One component per admin page |
| `src/navigation/` | Navigation model (`navConfig.ts`): sections, items, required scopes, AI generator deep links; `navLocation.ts` helpers |
| `src/components/nav/`, `src/components/AdminHeader.tsx` | Section bar, sub-navigation, mobile drawer, Quick Find (Ctrl+K) and user menu |
| `src/components/NavGuard.tsx`, `src/components/RequireScope.tsx` | Route guard that applies each page's scope and offers a persona switch |
| `src/lib/personas.ts` | Demo personas shown on the login page and suggested on denied pages |
| `src/services/` | Functions/DAB/MCP API helpers, including the Functions OAuth interceptor and `dabFetch` (authenticated DAB GraphQL/REST fetch) |
| `src/lib/permissions.ts`, `src/hooks/useCan.ts`, `src/components/Can.tsx` | Scope-based UI gating from the token's `scope` claim |
| `src/hooks/` | React Query hooks and live-update listeners |
| `src/context/AuthContext.tsx` | OAuth sign-in state and resource tokens |
| `docker-entrypoint.sh` | Writes `config.js` from Container App environment variables at start-up |

## Build and test

The portal runs only in Azure; build and test locally, then deploy.

```bash
cd app-admin
npm ci
npm run build
npm run lint
npm run typecheck
npm test
```

`npm test` runs the Vitest suite (jsdom): `dabFetch` headers and token-refresh retry,
the DAB REST hooks using it, and scope gating. The cross-frontend live-updates regression
(`node --experimental-vm-modules --test tests/scripts/test-live-updates.mjs`) covers its
event batching and no-polling rule.

## API calls and permissions

- Send every DAB call (GraphQL or REST) through `graphqlClient` or `dabFetch` from
  `@/services/dabFetch`; they attach the DAB-audience bearer token and `X-MS-API-ROLE`.
  Do not call DAB with plain `fetch`. Functions calls use plain `fetch`; the
  interceptor in `src/services/functionsAuthInterceptor.ts` adds the Functions token.
- Gate actions with `useCan(Scopes.X)` or `<Can scope={Scopes.X}>` so roles without the
  required scope do not see (or cannot click) them. This is UI only; DAB and Functions
  remain authoritative.

## Monitoring and browser observability

`/monitoring` and its navigation entry require executive-admin and `monitoring.read`.
Capture controls additionally require `monitoring.write`; the Functions API remains
authoritative. The page reads the protected summary (`1h`, `6h`, `24h`), trace and capture
contracts using Functions-audience tokens. It shows source timestamps, observed zeros,
unknown/null counters, partial/forbidden/throttled/unavailable outcomes and retained stale
snapshots separately. Source rows and trace timelines are real backend projections, not
sample/demo telemetry. Azure ingestion is delayed: application push events invalidate
cached reads but do not prove that telemetry has arrived.

The existing Web PubSub connection, fixed-window batching, in-flight follow-ups and
focus/reconnect recovery drive reads; there is no polling or manual refresh control.
Rich capture is off by default, explicitly session/job selected and server-bounded to
15 minutes/100 root operations. The countdown is display-only. Stop does not delete
ingested content; supported reasoning summaries may be absent and provider-managed
tracing remains independent. Operator portal/workbook/Grafana links require separate
Entra/RBAC access.

Session capture selects the server-issued monitoring session GUID shown in an owned
chat. It is recovered from stored conversation metadata after ownership verification,
not inferred from a caller ID, tab or arbitrary trace header. Rich job capture is supported
only for persisted manufacturing agent runs using their exact canonical `RunId`. The
consumer verifies stored order/customer/nonterminal provenance and shares one root across
retries; queue `CaptureId` does not enable capture. Captured content is the application
request and parsed hosted findings/actions output, not internal hosted tool traces,
hidden reasoning or provider-managed content. Other jobs remain metadata-only.
No arbitrary capture header or browser token enables rich tracing.
Container CPU/memory limits are per replica while platform metric rollups can span
replicas/revisions; the view does not invent pressure percentages from those values.

Browser telemetry disables header capture, restricts W3C correlation to configured
solution hosts, normalizes routes and centrally redacts URL queries, nested/serialized
credentials and error content. React/query/mutation/HTTP failures and HTTP-200 GraphQL
logical errors retain separate outcomes; Web Vitals and realtime connection states
contain no signed URLs or message payloads. Set `VITE_BUILD_VERSION` at build time to
identify a known build; otherwise the version is unknown.

Focused tests: `npm test -- src/pages/MonitoringPage.test.tsx src/services/monitoringService.test.ts src/lib/browserSignals.test.ts src/components/TelemetryErrorBoundary.test.tsx`.

## Configuration

At container start `docker-entrypoint.sh` writes `window.APP_CONFIG` (`API_URL`,
`API_FUNCTIONS_URL`, `API_MCP_URL`, `APPINSIGHTS_CONNECTIONSTRING` and app links).
See [runtime configuration](../docs/apps/admin-portal.md#runtime-configuration)
and the [environment variables reference](../docs/reference/environment-variables.md).

## Deploy

```bash
azd deploy app-admin --no-prompt
```

## Related docs

- [Business Management Portal guide](../docs/apps/admin-portal.md)
- [Executive business reviews](../docs/features/executive/business-reviews.md)
- [Reporting](../docs/features/finance/reporting.md)
- [Foundry agents](../docs/features/ai/foundry-agents.md)
- [Shopping simulator](../docs/features/simulators/shopping-simulator.md)
- [Real-time eventing](../docs/architecture/realtime-eventing.md)
- [Functions routes](../docs/reference/functions-routes.md)
