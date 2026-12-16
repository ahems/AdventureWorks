---
title: Functions API OAuth resource server
summary: How the api-functions worker middleware validates api-mcp-issued, Functions-audience JWTs and applies per-route tier, scope, category and ownership policy to all 231 HTTP functions, with FUNCTIONS_OAUTH_MODE=enforced.
audience: [developer, security-reviewer, ai-agent]
components: [api-functions, api-mcp, app, app-admin, app-manufacturing, infra]
related: [../authentication/END_TO_END_AUTHENTICATION.md, ../../architecture/identity-and-auth.md, ROUTE_SCOPE_MATRIX.md, ../mcp-oauth/README.md, ../../testing/AZURE_AUTHENTICATED_SCRIPTS.md]
---

# Functions API OAuth Authorization

For cross-solution coverage and executable validation, see
[end-to-end authentication assurance](../authentication/END_TO_END_AUTHENTICATION.md);
for a short overview see [identity and authentication](../../architecture/identity-and-auth.md).
Use the assurance runner's reflected inventory to detect route changes.

> Extends the self-contained AdventureWorks OAuth demo — which also protects the **MCP**
> server ([`docs/features/mcp-oauth`](../mcp-oauth/README.md)) and the **DAB** GraphQL/REST
> API (JWT config in [`api/dab-config.json`](../../../api/dab-config.json), see
> [`api/README.md`](../../../api/README.md)) — to the **`api-functions`** HTTP surface.
>
> The `api-functions` resource server validates api-mcp-issued bearer
> tokens and applies per-route scope/category/ownership checks, with `FUNCTIONS_OAUTH_MODE=enforced`.
> All three first-party apps attach per-user Functions tokens minted silently from their sign-in
> refresh token, and api-mcp attaches a self-minted **service token** to the calls its MCP tools
> proxy. Only the explicit Tier P routes are reachable anonymously. See
> [Enforcement modes](#enforcement-modes) and [Remaining limitations](#remaining-limitations).

## Contents

- [What this covers](#what-this-covers)
- [Trigger inventory](#trigger-inventory)
- [Relationship to the MCP and DAB OAuth work](#relationship-to-the-mcp-and-dab-oauth-work)
- [Caller topology (who calls api-functions)](#caller-topology-who-calls-api-functions)
- [Authorization tiers](#authorization-tiers)
- [MCP-proxied routes — api-mcp service token](#mcp-proxied-routes--api-mcp-service-token)
- [Two design problems and their resolutions](#two-design-problems-and-their-resolutions)
- [Scopes and roles](#scopes-and-roles)
- [Ownership / record-level authorization](#ownership--record-level-authorization)
- [Resource identifier / audience design](#resource-identifier--audience-design)
- [Route-to-scope matrix](#route-to-scope-matrix)
- [Enforcement modes](#enforcement-modes)
- [Deployment wiring](#deployment-wiring)
- [Remaining limitations](#remaining-limitations)
- [Source map](#source-map)

## What this covers

### Executable worker boundary coverage

The [middleware matrix](../../../api-functions.Tests/FunctionsAuthorizationMiddlewareTests.cs)
invokes the real `FunctionsAuthorizationMiddleware` and access-token validator with
RSA-signed tokens, SDK HTTP request features and the SDK's real invocation-result
feature. It does not replace middleware decisions with mocked outcomes. The
test-only fixture uses reflection to construct the SDK's internal gRPC binding
feature; an incompatible SDK change fails the tests rather than silently skipping it.

For every protected policy it checks missing-token denial, wrong-scope denial,
matching internal access with signed subject/owner projection and consumer
category behavior. Every denial requires zero handler calls, an anonymous current
identity and the actual JSON response/status/challenge. Public policies remain
public even with an unusable token. Additional cases cover wrong MCP/DAB audiences,
issuer, signature, expiry, unknown category, malformed tokens, missing validator
configuration, unclassified HTTP functions and explicit non-enforcing/non-HTTP modes.
Forged client principal/role headers and query owner IDs cannot replace the signed identity.
Structurally invalid JWTs are rejected before metadata retrieval. Well-formed tokens
still require normal signing-key, issuer, audience and lifetime validation and fail
closed if OAuth metadata is unavailable.

The middleware matrix and `FunctionAuthorizationRegistryTests` together cover every
classified policy; there is no startup coverage check in the Functions host, but in
enforced mode an unclassified HTTP function is denied. The assurance runner
reconciles exact current-run TRX case names against its reflected inventory:
missing/skipped/duplicated/new-policy evidence cannot pass. It keeps a separate
BLOCKED obligation for a complete real host/route-binding and mutation-side-effect
matrix and for SQL-backed ownership. The middleware challenge trims the issuer's
trailing slash before advertising `/.well-known/oauth-protected-resource`.

Run the offline middleware tests with existing restored dependencies:

```bash
dotnet test api-functions.Tests/api-functions.Tests.csproj --no-restore \
  --filter FullyQualifiedName~FunctionsAuthorizationMiddlewareTests
```

The live/all assurance profile additionally performs reviewed GET host denials
for absent/malformed/cross-audience tokens, manufacturing scope isolation, forged
internal headers and a reusable consumer. It also sends deliberately invalid
order-header/detail payloads with absent and malformed tokens; those payloads
cannot create an order. It requires the exact status, JSON policy error and
canonical metadata challenge, not just any 401/403. Missing fixtures remain
BLOCKED. These checks do not establish the complete deployed-handler matrix or
valid-token ownership and side effects.

`api-functions` is the .NET-isolated Azure Functions app (running on Flex Consumption) that
provides custom business logic for the e-shop, admin, and manufacturing frontends, plus AI
agent hosting and simulators. Every one of its **231 HTTP-triggered Functions is declared
`AuthorizationLevel.Anonymous`** at the platform level; authorization is applied by the OAuth
middleware instead. Each route is either explicitly public or an OAuth-protected resource with
a scope and access mode, using the same authorization server, scope catalog and validation
approach as MCP and DAB.

Non-HTTP queue, SQL, timer and Durable triggers are internal and not externally
reachable; their Azure dependency identities still require separate assurance.

## Trigger inventory

| Trigger kind | Count | In scope for OAuth? |
| ------------ | ----- | ------------------- |
| HTTP (`HttpTrigger`) | 231 | **Yes** — classified in the matrix |
| Queue (`QueueTrigger`) | 17 | No — internal |
| Event Hubs (`EventHubTrigger`) | 1 | No — internal |
| Timer (`TimerTrigger`) | 3 | No — internal |
| Durable activity / orchestration | 6 / 2 | No — internal |

`Program.cs` uses `ConfigureFunctionsWebApplication()` (ASP.NET Core integration), so a
JWT-validation **middleware** (`IFunctionsWorkerMiddleware`,
[`FunctionsAuthorizationMiddleware`](../../../api-functions/Auth/FunctionsAuthorizationMiddleware.cs))
is the enforcement point — the same signature/issuer/audience/lifetime/subject/scope checks
used by the MCP and DAB resource servers, validating against the api-mcp JWKS. Enforcement is
gated by [mode](#enforcement-modes); the deployed mode is `enforced`.

## Relationship to the MCP and DAB OAuth work

The authorization server (OpenIddict, hosted in **api-mcp**) is already **multi-resource**
(RFC 8707): it mints short-lived, resource-bound JWTs for the MCP resource (`{issuer}/mcp`) and
the DAB resource (`{issuer}/dab`), signs them with a Key Vault-backed RSA key, and exposes JWKS.
Protecting Functions adds **one more resource identifier** (`{issuer}/functions`) to the same
server — `api-functions` becomes a pure **resource server** that validates tokens via the api-mcp
JWKS and needs **no Key Vault access of its own**. This keeps the least-privilege story clean and
reuses all existing building blocks.

## Caller topology (who calls api-functions)

Understanding every caller is what determines the tiers — especially which endpoints must stay
anonymous to avoid breaking existing behavior.

```mermaid
flowchart LR
  subgraph Browsers
    ESHOP[app / e-shop<br/>anonymous + consumer]
    ADMIN[app-admin<br/>employees only]
    MFG[app-manufacturing<br/>manufacturing staff only]
  end
  MCP[api-mcp<br/>MCP tools]
  FUNC[api-functions<br/>231 HTTP Functions]

  ESHOP -->|catalog, addresses, receipts,<br/>agent/chat, pre-auth| FUNC
  ADMIN -->|reporting, finance, simulators, reviews,<br/>B2B store, AI generation| FUNC
  MFG -->|warehouse, planning, agent,<br/>manufacturing/supply| FUNC
  ESHOP -.->|agent/chat forwards<br/>MCP-audience token| FUNC
  FUNC -->|forwards user token| MCP
  MCP -->|"manufacturing/supply/finance/simulator<br/>(api-mcp service token)"| FUNC
```

Two facts drive the design:

1. **`api-functions` → `api-mcp`.** The `agent/chat` endpoint already forwards the caller's
   **MCP-audience** token to the protected `/mcp` so agent tool calls run as the real user.
2. **`api-mcp` → `api-functions`.** Four proxy services (`ManufacturingService`,
   `SupplyChainService`, `FinanceService`, `SimulatorService`) call 46 Functions endpoints,
   backing the manufacturing/supply/finance/simulator MCP tools, with an **api-mcp service token**.

## Authorization tiers

Every route is assigned exactly one tier (full list in
[`ROUTE_SCOPE_MATRIX.md`](./ROUTE_SCOPE_MATRIX.md)):

| Tier | Name | Meaning | Count |
| ---- | ---- | ------- | ----- |
| **P** | Anonymous | No token. Public catalog, discovery, health, password-reset pre-auth, consumer signup, and bounded cart capability handlers. | 20 |
| **A** | Authenticated (group-scoped) | Valid Functions token + `realtime.connect`; group grants also require the mapped domain scope/category. | 1 |
| **C** | Consumer (ownership) | Valid token + business scope; consumers are restricted to their **own** records. Some handlers also constrain internal callers. | 20 |
| **I** | Internal-only | Valid token + business scope + **non-consumer category** (defense-in-depth). Includes the 46 MCP-proxied routes. | 190 |
| | | **Total** | **231** |

## MCP-proxied routes — api-mcp service token

The 46 endpoints the four proxy services call are ordinary **Internal-only** routes.
api-mcp *is* the authorization server, so it mints its own Functions-audience token
in-process — no client secret, no extra grant, no network round-trip:

```mermaid
sequenceDiagram
  participant U as User (browser / agent)
  participant M as api-mcp (/mcp)
  participant F as api-functions
  U->>M: MCP tool call (MCP-audience user token)
  Note over M: tool policy checks the USER's scope<br/>(e.g. manufacturing.write)
  M->>M: FunctionsServiceTokenHandler mints a 5-min JWT<br/>aud={issuer}/functions, category=service
  M->>F: POST /api/manufacturing/begin (Bearer service token)
  Note over F: validates signature/iss/aud/exp via JWKS<br/>+ route scope + non-consumer category
  F-->>M: 200
  M-->>U: tool result
```

[`FunctionsServiceTokenHandler`](../../../api-mcp/AdventureWorks/Auth/FunctionsServiceTokenHandler.cs)
is a `DelegatingHandler` on the four proxy `HttpClient`s. The token carries `sub=service:api-mcp`,
`category=service`, only the scopes the proxied routes need (`manufacturing.read/write`,
`inventory.read`, `sales.read`, `admin.read/write`, `finance.read/write`, `people.read`,
`people.pay.read`, `people.write` — never `people.pay.write`) and an audit-only `obo_sub` with the end user's
subject. Because the MCP tool has already enforced the end user's scope, the service token never
widens what a user can do; browsers reach the same routes only with their **own** per-user token.

## Two design problems and their resolutions

1. **`agent/chat` audience conflict.** If `agent/chat` validated a *Functions* audience, it could
   not also forward an *MCP* audience token to `/mcp` (a token targets exactly one resource; the AS
   returns `invalid_target` for multiple). **Resolution:** keep the agent-host endpoints
   (`agent/chat`, `agent/status`) **anonymous pass-throughs** (Tier P). The anonymous e-shop
   assistant is preserved, and MCP tool authorization is still enforced downstream at `/mcp`.
2. **`api-mcp` → `api-functions` M2M.** Resolved by the in-process service token above.

## Scopes and roles

Reuses the shared business-domain catalog in
[`OAuthScopes.cs`](../../../api-mcp/AdventureWorks/Auth/OAuthScopes.cs). Distribution across the protected Function policies (Tier A/C/I):

| Scope | Routes |
| ----- | -----: |
| `manufacturing.read` | 43 |
| `admin.write` | 42 |
| `manufacturing.write` | 27 |
| `sales.read` | 23 |
| `admin.read` | 19 |
| `orders.write` | 9 |
| `orders.read` | 6 |
| `customers.write` | 5 |
| `customers.read` | 5 |
| `realtime.connect` | 1 |

`realtime.connect` is required to negotiate a browser Web PubSub capability. It does
not grant arbitrary group membership: the caller also needs each group's mapped
business scope, and internal groups require a recognized internal category.
The group-to-scope map is implemented and tested in `WebPubSubService`, and every
seeded role and frontend requests `realtime.connect`. The
`customers.write` scope remains required for self-owned address changes through
Functions. Scope assignments align with the sibling MCP matrix wherever a
parallel capability exists.

Roles resolve to scopes from source-controlled policy
([`ApplicationRoles.cs`](../../../api-mcp/AdventureWorks/Auth/ApplicationRoles.cs)).
The runtime does not query or require `Auth.RoleScope` or other authorization-catalog
tables. No permissions are hard-coded by user name.

## Ownership / record-level authorization

Tier C routes require the scope **and** record ownership. Ownership is resolved **server-side**
from the validated token's subject/owner claims (`customer_id` / `business_entity_id`), never from
a client-supplied identifier. Address endpoints overwrite consumer-supplied owner identifiers
with the signed owner, and id-addressed operations check the address link before reading or
mutating it. Consumer listings filter the SQL query by that owner before pagination.
Internal roles (with the same scope) retain unrestricted pagination.

The [address handler tests](../../../api-functions.Tests/AddressOwnershipTests.cs) exercise
two-owner, missing-owner, supplied-owner override and internal-compatibility cases with
the production camelCase serializer. Denied operations make no fake persistence reads or
mutations. Offline/all requires all exact current-run TRX cases to pass once; this handler
seam is not a SQL or running-host mutation proof.

Live/all uses GET-only address/person-address reads with the two retained consumers.
Nonempty fixtures must prove own-record success and the exact other-owner 403 error;
empty lists do not establish record ownership or nonempty pagination.
The standalone opt-in `--address-only` mode creates run-scoped fixtures through
Functions and DAB, records requests in an ephemeral test table, and verifies state
with read-only SQL. Exact owner/reference checks gate API cleanup; uncertain writes
or probes stop cleanup and are reported. See the
[authentication guide](../authentication/END_TO_END_AUTHENTICATION.md#target-and-assurance-status)
for current assurance results.

The [password handler tests](../../../api-functions.Tests/PasswordOwnershipTests.cs)
add two-owner/customer-type cases using `IPasswordService`. Consumer set/verify
is self-only; internal resets check the target is an individual customer before
writing, and internal verification is still self-only. Missing/unrecognized
identity context fails closed before storage. Worker token/scope enforcement
remains separate; signup stays public. Every exact current-run TRX case must pass
once in offline/all.

Live/all also uses the retained consumers for verification-only calls: correct
and incorrect own passwords, plus the exact other-owner denial in both
directions. No passwords are changed or accounts created. Customer-only reset
mutations and SQL persistence are not proven by these fake-write tests or
read-only host requests.

## Resource identifier / audience design

- New canonical resource identifier **`{issuer}/functions`** (env-overridable, e.g.
  `FUNCTIONS_RESOURCE_IDENTIFIER`), added to the AS `AllowedResources()` allow-list next to the MCP
  and DAB identifiers — mirroring exactly how DAB was added.
- Frontends request the Functions resource via the RFC 8707 `resource` parameter and receive a
  token with `aud = {issuer}/functions`. Because each token targets a single resource, the MCP,
  DAB, and Functions tokens are **audience-isolated** and are stored under separate keys — a token
  minted for one resource is rejected by the others.
- Issuer, resource URI, endpoints, and redirect URIs are derived from deployed configuration (the
  api-mcp FQDN); no Azure hostnames are hard-coded.

## Route-to-scope matrix

The complete, authoritative source classification of all 231 HTTP Functions is in
**[`ROUTE_SCOPE_MATRIX.md`](./ROUTE_SCOPE_MATRIX.md)** — grouped by functional area, with method,
route, tier, required scope, access mode, and ownership key for every endpoint. It is the source of
truth the resource server enforces. Completeness is checked by a reflection test
(`FunctionAuthorizationRegistryTests`) that fails if any HTTP-triggered `[Function]` is not
classified in the registry, and in enforced mode the middleware denies any unclassified
function. (api-mcp goes further for MCP tools and fails startup on an unclassified tool.)

## Enforcement modes

The resource server reads `FUNCTIONS_OAUTH_MODE`
([`FunctionsOAuthOptions`](../../../api-functions/Auth/FunctionsOAuthOptions.cs)). Enforcement is
only possible when the issuer, audience, and OIDC metadata address are all resolved from
configuration. Explicit `enforced` or `audit` with incomplete configuration fails
startup; invalid mode strings also fail instead of silently disabling protection.
An unset mode defaults to `disabled`; deployments set `enforced`.

| Mode | Token absent | Token present | Blocks? | Purpose |
| ---- | ------------ | ------------- | ------- | ------- |
| `disabled` | allowed | ignored | never | Explicit local pass-through; also the default when no mode is requested. Never valid for deployed assurance. |
| `audit` | allowed | validated; allow/deny logged to App Insights | never | Shadow mode for diagnosing a new client before enforcing. |
| `enforced` *(deployed)* | protected routes → `401` | validated + scope/category/ownership enforced | yes | Full enforcement. |

Infrastructure sets the mode to `enforced` in
[`infra/modules/flex-api-functions.bicep`](../../../infra/modules/flex-api-functions.bicep).
Tier P routes bypass middleware. `agent/chat` then validates an MCP-audience token
inside its handler; it is not an anonymous business endpoint.

### How each client obtains its Functions token

| Caller | Token source |
| ------ | ------------ |
| e-shop (`app/`) | Consumer token from the e-shop credential exchange; attached by `functionsFetch`. |
| admin (`app-admin/`) | Refresh-token resource switch to `{issuer}/functions`; attached to every Functions-bound `fetch` by [`functionsAuthInterceptor.ts`](../../../app-admin/src/services/functionsAuthInterceptor.ts). |
| manufacturing (`app-manufacturing/`) | Same pattern ([`functionsAuthInterceptor.ts`](../../../app-manufacturing/src/services/functionsAuthInterceptor.ts)). |
| api-mcp proxy tools | In-process service token ([`FunctionsServiceTokenHandler`](../../../api-mcp/AdventureWorks/Auth/FunctionsServiceTokenHandler.cs)). |
| AI agent chat | `agent/chat` is Tier P and receives the user's **MCP**-audience token, which it forwards to `/mcp`. |

## Deployment wiring

- **Authorization server:** api-mcp allows the `{issuer}/functions` resource, publishes
  protected-resource metadata and grants `customers.write` and `realtime.connect` to the
  relevant roles (`FunctionsResourceTokenTests`).
- **Resource server:** JWT-validation middleware
  ([`FunctionsAuthorizationMiddleware`](../../../api-functions/Auth/FunctionsAuthorizationMiddleware.cs))
  plus a visible per-route policy registry
  ([`FunctionAuthorizationRegistry`](../../../api-functions/Auth/FunctionAuthorizationRegistry.cs),
  mirroring the MCP tool registry) and Tier-C ownership checks
  ([`AddressFunctions`](../../../api-functions/Functions/AddressFunctions.cs),
  [`PasswordFunctions`](../../../api-functions/Functions/PasswordFunctions.cs)), with structured
  App Insights authorization telemetry.
- **Frontends:** the e-shop, admin and manufacturing apps attach per-user Functions tokens
  silently after sign-in. Admin and manufacturing sign-in is performed by the api-mcp
  authorization server, which rejects users whose category does not match the portal.
- **api-mcp proxy:** proxied endpoints are Internal-only and receive the in-process service token.
- **Infrastructure:** `flex-api-functions.bicep` sets `FUNCTIONS_JWT_ISSUER`,
  `FUNCTIONS_JWT_AUDIENCE` and `FUNCTIONS_OAUTH_MODE=enforced` from the deployed api-mcp FQDN.
- **Tests:** offline unit tests ([`api-functions.Tests`](../../../api-functions.Tests/)) cover
  registry completeness/no-stale entries, enforcement-mode resolution and token-claim projection;
  portal category gating tests are in
  [`api-mcp/AdventureWorks.Tests`](../../../api-mcp/AdventureWorks.Tests/PortalCategoryGatingTests.cs).

## Remaining limitations

- **Password-reset pre-auth flows and consumer signup stay anonymous by necessity** —
  `password/reset/*` and `signup` happen before the user has a token. `POST /api/password` and
  `POST /api/password/verify` require a token: consumers act only on themselves, staff may only
  reset **customer** passwords, and verify is self-only (no password oracle).
- **`agent/status` stays public.** `agent/chat` bypasses Functions-audience middleware
  but requires a validated MCP-audience user token in its handler before forwarding;
  tool authorization is additionally enforced at `/mcp`.
- **`openapi.json` / `swagger/ui` stay anonymous** and may describe internal routes — acceptable for
  a demo; the routes themselves are still protected.

## Source map

| Path | Role |
| ---- | ---- |
| [`ROUTE_SCOPE_MATRIX.md`](./ROUTE_SCOPE_MATRIX.md) | Complete source route → tier/scope/mode/ownership matrix (all 231 HTTP Functions) |
| [`api-mcp/AdventureWorks/Auth/OAuthScopes.cs`](../../../api-mcp/AdventureWorks/Auth/OAuthScopes.cs) | Shared business-domain scope catalog (reused) |
| [`api-mcp/AdventureWorks/Auth/ApplicationRoles.cs`](../../../api-mcp/AdventureWorks/Auth/ApplicationRoles.cs) | Role → scope mapping (reused) |
| [`api-mcp/AdventureWorks/Auth/AuthorizationServerOptions.cs`](../../../api-mcp/AdventureWorks/Auth/AuthorizationServerOptions.cs) | Resource identifiers / `AllowedResources()` (includes `functions`) |
| [`api-mcp/AdventureWorks/Services/{Manufacturing,SupplyChain,Finance,Simulator}Service.cs`](../../../api-mcp/AdventureWorks/Services/) | The four proxy services whose calls carry the api-mcp service token |
| [`api-functions/Auth/`](../../../api-functions/Auth/) | The resource server: policy registry, options, token validator, user model, and enforcement middleware |
| [`api-functions/Functions/AddressFunctions.cs`](../../../api-functions/Functions/AddressFunctions.cs) | Tier-C consumer record-ownership reference implementation |
| [`app/src/services/eshopOAuth.ts`](../../../app/src/services/eshopOAuth.ts) | E-shop credential exchange and silent DAB/Functions token refresh |
| [`infra/modules/flex-api-functions.bicep`](../../../infra/modules/flex-api-functions.bicep) | Injects issuer/audience/mode into the Flex Consumption Function App settings |
| [`api-functions.Tests/`](../../../api-functions.Tests/) | Offline resource-server unit tests (registry coverage, mode resolution, claim parsing) |
| [`docs/features/mcp-oauth/README.md`](../mcp-oauth/README.md) · [`api/README.md`](../../../api/README.md) | Sibling OAuth designs this extends (MCP + DAB) |
