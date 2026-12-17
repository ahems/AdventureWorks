---
title: Identity, authentication and authorization overview
summary: How AdventureWorks separates Azure managed-identity access from application-user OAuth, how api-mcp issues audience-bound tokens to each client, and where DAB, Azure Functions and MCP enforce scopes, roles and ownership.
audience: [developer, security-reviewer, demo-presenter, ai-agent]
components: [app, app-admin, app-manufacturing, api, api-functions, api-mcp, mcp-inspector, manufacturing-agent, infra]
related: [../features/authentication/END_TO_END_AUTHENTICATION.md, ../features/mcp-oauth/README.md, ../features/functions-oauth/README.md, ../features/mcp-oauth/TOOL_SCOPE_MATRIX.md, ../features/functions-oauth/ROUTE_SCOPE_MATRIX.md, ../testing/AZURE_AUTHENTICATED_SCRIPTS.md]
---

# Identity, authentication and authorization overview

AdventureWorks has two separate identity worlds:

1. **Azure infrastructure identity.** Services reach SQL, Storage, Key Vault, Web PubSub,
   Communication Services and Foundry with **managed identities**. No passwords or keys.
2. **Application users.** Customers and employees are rows in the AdventureWorks database.
   The **api-mcp** service runs an OpenIddict OAuth 2.0 authorization server that checks
   their AdventureWorks credentials and issues short-lived, audience-bound JWTs. This is
   not Microsoft Entra ID and needs no app registrations.

This page is the overview. For the complete trust model and assurance evidence read the
[end-to-end authentication guide](../features/authentication/END_TO_END_AUTHENTICATION.md).
For details see [MCP OAuth](../features/mcp-oauth/README.md) and
[Functions OAuth](../features/functions-oauth/README.md).

## Resources (audiences)

api-mcp is the issuer. Each token is bound to exactly one resource with an RFC 8707
`resource` parameter, so a token for one API is rejected by the others.

| Resource | Audience | Validated by |
| -------- | -------- | ------------ |
| MCP tools | `{issuer}/mcp` | api-mcp `/mcp` |
| Data API Builder | `{issuer}/dab` | DAB (JWT provider pointed at api-mcp) |
| Azure Functions | `{issuer}/functions` | `FunctionsAuthorizationMiddleware` |

## Clients and grants

| Client | Used by | Grant | Notes |
| ------ | ------- | ----- | ----- |
| `adventureworks-eshop` | Storefront | `urn:adventureworks:params:oauth:grant-type:eshop-credentials` | Consumers only; email + password posted to `/token` |
| `adventureworks-admin` | Business Management Portal | Authorization Code + PKCE (S256) | Employees only |
| `adventureworks-manufacturing` | Manufacturing portal | Authorization Code + PKCE | Manufacturing staff only |
| `adventureworks-inspector` | Hosted MCP Inspector | Authorization Code + PKCE | Employees and manufacturing staff |
| `mcp-inspector` | A separately run Inspector | Authorization Code + PKCE | Untrusted: shows a consent page |
| `adventureworks-agents` | Functions and hosted Manufacturing, Finance and People agents | `urn:adventureworks:params:oauth:grant-type:managed-identity` | Entra managed-identity assertion; MCP resource only |

Trusted first-party clients (all except `mcp-inspector`) skip consent and may request
`offline_access`. Their refresh token can be exchanged for a token for a **different**
resource, which is how each app gets its DAB, Functions and MCP tokens from one sign-in.

```mermaid
flowchart LR
  subgraph spa["Browser apps"]
    eshop["Storefront"]
    admin["Business Management Portal"]
    mfg["Manufacturing"]
    insp["Inspector gateway"]
  end
  subgraph wl["Workloads"]
    fn["Functions"]
    ha["Hosted operational agents"]
  end
  as["api-mcp authorization server<br/>/token · /authorize · /login"]
  dab["DAB"]
  func["Functions API"]
  mcp["/mcp tools"]

  eshop -->|"eshop-credentials → DAB token,<br/>refresh → Functions, MCP"| as
  admin -->|"PKCE → DAB token,<br/>refresh → Functions, MCP"| as
  mfg -->|"PKCE → DAB token,<br/>refresh → Functions"| as
  insp -->|"PKCE ×2 → MCP + DAB tokens"| as
  fn -->|"managed-identity grant"| as
  ha -->|"managed-identity grant"| as
  as -.->|"aud …/dab"| dab
  as -.->|"aud …/functions"| func
  as -.->|"aud …/mcp"| mcp
```

| Token | Lifetime |
| ----- | -------- |
| Access token | 10 minutes (configurable 1–60) |
| Authorization code | 5 minutes, single use |
| Refresh token | 12 hours absolute, not sliding (configurable 1–168) |
| Login cookie | 30 minutes |

Tokens are signed with RS256 using the RSA 3072 `mcp-signing` certificate from Key Vault, which
api-mcp reads with its managed identity. The `/token` credentials grant is limited to 20
requests per minute per IP (code, refresh and managed-identity grants to 300), and `/login`
to 10.

## Users, roles and scopes

A user's **role** comes from the database, never from the user name. An individual
customer (`PersonType` `IN`) is a `consumer`; employees (`EM`) get a role from their current
department. Other person types (store, vendor and general contacts, sales persons) cannot
sign in.

| Role | Department(s) | Scopes besides `mcp.access`, `realtime.connect`, `products.read` |
| ---- | ------------- | ----------------------------------------------------------------- |
| `consumer` | Individual customer (`IN`) | `orders.read`, `orders.write`, `customers.read`, `customers.write` |
| `sales-admin` | Sales (3) | `sales.read`, `customers.read`, `customers.write`, `orders.read`, `admin.read` |
| `marketing-admin` | Marketing (4) | `sales.read`, `customers.read`, `customers.write`, `admin.read`, `admin.write` |
| `inventory-admin` | Purchasing (5), Shipping and Receiving (15) | `inventory.read`, `manufacturing.read`, `admin.read` |
| `manufacturing-engineer` | Production (7), Production Control (8) | `inventory.read`, `manufacturing.read`, `manufacturing.write`, `collaboration.read` |
| `hr-admin` | Human Resources (9) | `admin.read`, `people.read`, `people.write`, `people.pay.read`, `people.pay.write`, `collaboration.read` |
| `finance-admin` | Finance (10) | `sales.read`, `customers.read`, `orders.read`, `inventory.read`, `manufacturing.read`, `admin.read`, `finance.read`, `finance.write`, `collaboration.read` |
| `it-admin` | Information Services (11) | `sales.read`, `customers.read`, `customers.write`, `inventory.read`, `manufacturing.read`, `orders.read`, `orders.write`, `admin.read`, `admin.write`, `collaboration.read`, `collaboration.diagnostics` |
| `executive-admin` | Executive (16) | Commerce and finance, monitoring, MCP administration, People and compensation read-only, executive reviews and decisions, collaboration, and organizational memory. No manufacturing or People writes. |
| `operations-admin` | Any other department | `sales.read`, `customers.read`, `customers.write`, `orders.read`, `inventory.read`, `admin.read` |

The issuer's [role-to-scope map](../../api-mcp/AdventureWorks/Auth/ApplicationRoles.cs) is
the source of truth. In business reviews, `collaboration.read` opens the collaboration
surface; department membership, case ownership and receiver policy still constrain what
can be seen or decided. IT diagnostics are sanitized. Executive approval of a review
does not authorize a departmental write.

Token claims: `sub` (the lowercased `Person.rowguid`), `name`, `category`
(consumer, employee, manufacturing or service), `app`, `role`, `roles` and `scope`.
Consumer DAB and Functions tokens also carry **ownership claims** `customer_id` and
`business_entity_id`. No ID token is issued.

## Where authorization is enforced

```mermaid
flowchart TB
  req["Request with Bearer token"] --> which{"Target"}
  which -->|DAB| d1["Validate issuer, audience,<br/>signature, lifetime"]
  d1 --> d2["X-MS-API-ROLE must be in roles claim"]
  d2 --> d3["Entity permission for role<br/>(actions, field include/exclude)"]
  d3 --> d4["Database policy, e.g.<br/>CustomerID eq claims.customer_id"]
  which -->|Functions| f1["Middleware (FUNCTIONS_OAUTH_MODE=enforced)"]
  f1 --> f2{"Route tier"}
  f2 -->|Public| f6["Run handler"]
  f2 -->|"Consumer / Internal / Group"| f3["Scope check"]
  f3 --> f4["Internal routes: non-consumer category"]
  f4 --> f5["Handler ownership check<br/>from signed claims"]
  f5 --> f6
  which -->|MCP| m1["Identity + mcp.access"]
  m1 --> m2["Tool scope"]
  m2 --> m3["Access mode: Public / SelfOrInternal / InternalOnly"]
  m3 --> m4["Service-principal allow-list"]
  m4 --> m5["Autonomy guard + confirmation"]
```

- **DAB** — role permissions on each of the 70 entities, with row filters such as
  `@item.CustomerID eq @claims.customer_id`. Without a token the caller is `anonymous`
  (read-only catalog). See the [DAB entity reference](../reference/dab-entities.md).
- **Functions** — HTTP functions are anonymous at the platform level; worker middleware
  applies the per-route policy from `FunctionAuthorizationRegistry`. Unclassified
  functions are denied. See
  [ROUTE_SCOPE_MATRIX.md](../features/functions-oauth/ROUTE_SCOPE_MATRIX.md).
- **MCP** — each tool has a required scope and access mode. Self-or-internal tools replace a consumer's
  `customerId` with the caller's own. See
  [TOOL_SCOPE_MATRIX.md](../features/mcp-oauth/TOOL_SCOPE_MATRIX.md).
- **Web PubSub** — group grants are computed from scopes at negotiate time; see
  [real-time eventing](realtime-eventing.md#groups-and-who-may-join).

## Service identities in the token system

- **Functions → MCP**: AI agents call MCP tools with the signed-in user's MCP token
  (delegated). Server-initiated AI jobs use a managed-identity token whose principal must
  be listed in `MCP_TRUSTED_SERVICE_PRINCIPAL_IDS`; it is limited to 12 tools.
- **Hosted manufacturing agent → MCP**: managed-identity grant; limited to 20 tools, and
  write tools need the agent configuration to be in FullyAutonomous mode.
- **Hosted Finance agent → MCP**: managed-identity grant; limited to 14 finance tools, and its
  four action tools need the AI Finance Manager to be in FullyAutonomous mode.
- **Hosted People agent → MCP**: managed-identity grant with an explicit People tool
  allowlist. It does not get compensation-write authority.
- **Functions → Executive Advisor / Business Review Specialist**: Entra access to
  Foundry endpoints, not delegated MCP access. Functions checks approval and receiver
  policy before sharing scoped evidence; neither host gets end-user credentials.
- **api-mcp → Functions**: proxy tools call Functions with a 5-minute service token
  (`sub=service:api-mcp`, `obo_sub` = the user) after the user's own scope has been checked.

## Hosted MCP Inspector

The Inspector gateway runs two PKCE flows (MCP, then DAB) with client
`adventureworks-inspector`, keeps both tokens server-side behind a `__Host-aw-inspector`
cookie, and proxies only the api-mcp `/mcp` and DAB `/mcp` endpoints. See
[MCP Inspector](../apps/mcp-inspector.md).

## Testing with real tokens

Use `scripts/utilities/azure-auth.py` to sign in as a seeded identity and call the deployed
APIs: `--identity manufacturing` (Peter, `manufacturing-engineer`), `--identity admin`
(Ken, `executive-admin`), `--identity finance` (Wendy, `finance-admin`),
`--identity it-admin` (Jean, `it-admin`), `--identity sales` (Brian, `sales-admin`),
`--identity marketing` (David, `marketing-admin`) or `--identity purchasing`
(Sheela, `inventory-admin`) or `--identity hr` (Paula, `hr-admin`).

```bash
python3 scripts/utilities/azure-auth.py request \
  --identity manufacturing --resource functions --path /api/manufacturing/status
```

See [Authenticated local scripts](../testing/AZURE_AUTHENTICATED_SCRIPTS.md).

## Related documentation

- [End-to-end authentication assurance](../features/authentication/END_TO_END_AUTHENTICATION.md)
- [MCP OAuth authorization server](../features/mcp-oauth/README.md)
- [Functions OAuth resource server](../features/functions-oauth/README.md)
- [Request flows](request-flows.md)
- [api-mcp service](../services/api-mcp.md)
