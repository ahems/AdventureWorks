---
title: Storefront app (app/) — React SPA on Azure Static Web Apps
summary: Component README for the AdventureWorks customer storefront; how to run, build, test, configure and deploy it, with links to the full storefront guide.
audience: [developer, ai-agent]
components: [app]
related: [docs/apps/storefront.md, docs/architecture/realtime-eventing.md, docs/features/monitoring/HEALTH_DIAGNOSTICS.md, docs/operations/deployment.md]
---

# Storefront app (`app/`)

The customer-facing AdventureWorks e-shop: browse and search the catalog, manage a
cart, check out, view orders and receipts, chat with the AI assistant and switch
between 23 locales. It reads catalog data from the DAB GraphQL API, calls Azure
Functions for business workflows and signs users in through the api-mcp OAuth server.
For the page-by-page guide, see **[docs/apps/storefront.md](../docs/apps/storefront.md)**.

**Tech and hosting:** React 19, TypeScript, Vite, Tailwind CSS, shadcn/ui and TanStack
Query, built locally and deployed to **Azure Static Web Apps** (azd service `app`).

## Key folders

| Path | Contents |
|---|---|
| `src/pages/`, `src/components/` | Routes and UI components |
| `src/data/apiService.ts`, `src/hooks/` | GraphQL data service and React Query hooks |
| `src/hooks/useRealTimeUpdates.ts` | Web PubSub event → query-invalidation dispatcher |
| `src/locales/` | Bundled translation JSON (23 locales) |
| `scripts/` | Build-time config generation and `node --test` regression tests |
| `staticwebapp.config.template.json` | SPA fallback, sitemap redirect and security headers |

## Build and test

The storefront runs only in Azure; build and test locally, then deploy.

```bash
cd app
npm ci
npm run build        # generates config.js and builds dist/
npm run lint
npm run typecheck    # tsc --noEmit for tsconfig.app.json and tsconfig.node.json
node --test scripts/*.test.mjs
```

The storefront has no `npm test` script; run the `node --test` files directly. The
cross-frontend live-updates regression is
`node --experimental-vm-modules --test tests/scripts/test-live-updates.mjs` (from the repo root).

## Demo cold starts

Every new document load shows a full-screen, bike-themed **Demo pit stop** until
the existing quick health checks pass: a real DAB GraphQL/SQL catalog read,
Functions liveness, and required dependencies including SQL, storage and MCP/OAuth
readiness. Shop routes, sign-in, data providers and realtime connections mount only
afterward; navigating within the ready SPA does not repeat the gate.

Startup checks retry serially with a five-second pause, have a three-minute total
deadline, and stop on success, failure or unmount. There is no background keep-warm
traffic or change to push-based data freshness. A timeout keeps the shop blocked
and offers a deliberate retry or `/health` diagnostics, which bypasses the gate.
Optional AI/email capabilities do not block opening and are not invoked by startup.
The rotating local icons/text respect reduced-motion preferences; startup copy uses
the common translation namespace (English fallback for untranslated locales).

The gate also links to the other demo apps (new tab) using `APP_ADMIN_URL` and
`APP_MANUFACTURING_URL` from runtime `config.js`. `scripts/hooks/predeploy.sh` copies
these optional azd outputs into `.env.production`. A link is hidden when its value is
unset or not an absolute `https:` URL.

Beside the gate, a shuffled **Things to try** carousel showcases features across the
shop, Admin and Manufacturing apps. Admin and Manufacturing tips appear only when that
app's link is configured. Add a tip as a `tips` entry in `StorefrontWarmup.tsx` plus
`warmup.tips.items.<key>.{title,body,where}` in `src/locales/en/common.json`;
`scripts/storefront-warmup.test.mjs` checks the two stay in sync.

Run `node --test scripts/storefront-warmup.test.mjs scripts/health-checks.test.mjs`
for offline startup/readiness regressions. After deployment, open a fresh tab after
the backend has gone idle: navigation/sign-in must be absent during warm-up, then
appear automatically after readiness passes. Check a direct `/auth` visit too.
Verify failure/retry and that no startup requests continue after the shop opens.

## Browser observability

The existing Application Insights browser SDK sends W3C correlation only to configured
solution API hosts. Request/response header capture is disabled; the outbound
`telemetrySafety` gate removes URL queries/fragments, normalizes identifier-bearing
routes and redacts nested/serialized credential and error content.
React boundaries and query/mutation cache callbacks report failures without changing
toasts, retries or error screens. HTTP-200 GraphQL errors are distinct from transport
success. Bounded response inspection is supplemented by GraphQL-client handled errors.
LCP, INP and CLS are reported once per document when measurable; missing measurements
are explicitly unavailable. Realtime telemetry records connection outcomes, not messages
or signed negotiate URLs. `VITE_BUILD_VERSION` identifies a supplied build, otherwise
version is explicitly unknown. Storefront `/health` remains a separate diagnostics view.

Run `node --test scripts/telemetry-privacy.test.mjs` for all three apps' redaction tests.

## Configuration

Runtime values come from `window.APP_CONFIG` in `/config.js` (generated during
`azd deploy`), falling back to `VITE_API_URL`, `VITE_API_FUNCTIONS_URL` and
`VITE_API_MCP_URL`, which `predeploy.sh` writes to `.env.production`. See
[runtime configuration](../docs/apps/storefront.md#runtime-configuration) and the
[environment variables reference](../docs/reference/environment-variables.md).

## Deploy

```bash
azd deploy app --no-prompt
```

The predeploy hook writes `.env.production` and `staticwebapp.config.json`; see
[deployment](../docs/operations/deployment.md).

## Related docs

- [Storefront guide](../docs/apps/storefront.md)
- [Health diagnostics (`/health`)](../docs/features/monitoring/HEALTH_DIAGNOSTICS.md)
- [Real-time eventing](../docs/architecture/realtime-eventing.md)
- [Localization](../docs/features/i18n/localization.md)
- [DAB naming conventions](../docs/architecture/dab-naming-conventions.md)
- [Testing strategy](../docs/testing/testing-strategy.md)
