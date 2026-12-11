# Transport security and post-quantum readiness

This page lists where AdventureWorks negotiates TLS or signs tokens, and which
settings the source controls. It also gives a staged plan for post-quantum
cryptography (PQC). The plan covers two threats:

- **Harvest now, decrypt later.** Someone records traffic today and decrypts it
  once a cryptographically relevant quantum computer exists. The fix is
  post-quantum *key exchange*: hybrid ML-KEM (FIPS 203) in TLS 1.3.
- **Forged signatures.** This matters only once such a computer exists. The fix
  is post-quantum *signatures*: ML-DSA (FIPS 204), for JWTs and certificates.

Key exchange is the urgent part, because recorded traffic stays exposed. Signatures
can wait for platform support, since they only need replacing before a quantum
computer can forge them.

## Inventory

| Path | Who controls TLS | Setting in source | PQC key exchange today |
|---|---|---|---|
| Browser or client → Function App | Platform (App Service front ends) | `minTlsVersion` and `scmMinTlsVersion` `1.3`, `httpsOnly`, FTPS disabled, HTTP/2 ([`flex-api-functions.bicep`](../../infra/modules/flex-api-functions.bicep)) | Yes, when the client offers it: App Service negotiates hybrid `X25519MLKEM768` on TLS 1.3 |
| Services → Azure SQL (private endpoint) | Azure SQL gateway | `minimalTlsVersion: '1.3'` ([`database.bicep`](../../infra/modules/database.bicep)); clients use `Encrypt=Strict` (TDS 8.0) | Not documented by Azure SQL |
| Azure SQL Change Event Streaming → Event Hubs | Event Hubs | `minimumTlsVersion: '1.2'` ([`eventhubs.bicep`](../../infra/modules/eventhubs.bicep)); Event Hubs rejects a `'1.3'` minimum | No: probe negotiated classical P-256 on 443 and 9093 |
| Services → Storage (private endpoints) | Storage | `minimumTlsVersion: 'TLS1_2'`; Storage has no `TLS1_3` minimum, but negotiates TLS 1.3 when the client offers it | Not documented |
| Clients → Container Apps ingress (DAB, api-mcp, admin, manufacturing, MCP Inspector) | Container Apps environment | None available; ingress accepts TLS 1.2 and 1.3 | No: probe negotiated classical X25519 |
| Storefront → Static Web Apps | Platform | None available; accepts TLS 1.2 and 1.3 | Yes: probe negotiated hybrid `X25519MLKEM768` |
| Services → Key Vault, Container Registry, Web PubSub, Communication Services, Foundry | Platform | None available; Azure retired TLS 1.0 and 1.1 on these endpoints | No for Key Vault and Web PubSub (probe negotiated classical P-256); others not probed |
| Node.js containers → outbound HTTPS (admin and manufacturing startup, MCP Inspector gateway, auth test container) | Node.js / OpenSSL | `node:24-bookworm-slim` (OpenSSL 3.5) | Yes: Node 24 offers `X25519MLKEM768` by default |
| .NET services → outbound HTTPS (Functions, api-mcp, DAB) | Platform OpenSSL | None; depends on the base image | Not until the base image ships OpenSSL 3.5 or later |
| api-mcp OAuth JWT signing | api-mcp, Key Vault certificate | RSA **3072** `mcp-signing` certificate, RS256 ([`postprovision.sh`](../../scripts/hooks/postprovision.sh)) | Not applicable (signature) |
| JWT validation (Functions, DAB, api-mcp managed-identity assertions) | Each service | Functions and api-mcp accept only RS256 | Not applicable (signature) |

## Decisions

### TLS 1.3 minimums where the platform allows

Functions and Azure SQL reject clients older than TLS 1.3. All callers
are modern Azure SDKs, Microsoft.Data.SqlClient, browsers or Node 24, so none is
locked out. TLS 1.3 is also the only version that carries the hybrid ML-KEM
groups.

Event Hubs stays at an explicit TLS 1.2 minimum. A deployment with
`minimumTlsVersion: '1.3'` failed with `InvalidMinTLSValue: The specified
minimumTLSVersion 1.3 is unsupported`, although the API schema accepts the value.

The Function App applies the TLS settings in both `siteConfig` and the
`config/web` CORS resource, because that later PUT would otherwise reset them to
the defaults.

Storage, Container Apps ingress, Static Web Apps, Key Vault, Container Registry,
Web PubSub, Communication Services and Foundry have no TLS 1.3 minimum setting.
They still negotiate TLS 1.3 with clients that offer it.

### Strict encryption (TDS 8.0) for every SQL client

Azure SQL accepts TLS 1.3 only through TDS 8.0, which clients select with
`Encrypt=Strict`. TDS 8.0 also starts TLS before any TDS traffic and always
validates the server certificate. The deployed connection string in
[`database.bicep`](../../infra/modules/database.bicep) feeds both
`SQL_CONNECTION_STRING` (Functions) and `DATABASE_CONNECTION_STRING` (DAB).

The seed job's `azure-powershell` image does not include Microsoft.Data.SqlClient,
and the legacy System.Data.SqlClient cannot do TDS 8.0. The
[seed image](../../seed-job/dockerfile) therefore installs a pinned `SqlServer`
PowerShell module, which bundles Microsoft.Data.SqlClient. The seed scripts fail
clearly if that type is missing, instead of falling back to the legacy client.

### RSA-3072 signing as an interim step

The `mcp-signing` certificate is RSA 3072. That matches the classical strength of
the AES-128 and P-256 primitives used elsewhere. RSA 3072 does not resist quantum
attacks, but it keeps today's margin until ML-DSA signing is available end to end.
The certificate is created only when it does not already exist, so the larger key
applies to newly created environments.

### Algorithm allowlists on JWT validation

The Functions token validator and api-mcp's managed-identity assertion validator
set `ValidAlgorithms` to RS256. JWKS keys do not carry an `alg` value, so without
the allowlist any RSA algorithm the key supports would be accepted. With an
explicit allowlist, a later move to ML-DSA or composite signatures is a deliberate
change, and the move can't be forced by downgrading the algorithm.

### Node.js 24 for PQC-capable outbound TLS

Node 24 bundles OpenSSL 3.5, which offers the hybrid `X25519MLKEM768` group by
default. Node 20 bundles OpenSSL 3.0, which has no ML-KEM support and offers only
classical groups such as `X25519`. All Node images, CI workflows and the dev
container now use Node 24. Hybrid key exchange still happens only when the
server also supports it; see [Probe results](#probe-results).

The Microsoft Container Registry Docker Hub mirror publishes Node images only up
to version 20, so the admin and manufacturing images use Docker Hub
`node:24-bookworm-slim`, as MCP Inspector already did. Remote ACR builds are
therefore subject to Docker Hub pull limits.

## Risks to verify after recreating the environment

These changes affect provisioning, so they apply only when the environment is
recreated. After recreation and a successful seed job, check the following:

1. **SQL access with `Encrypt=Strict`.** The seed job finishes, and DAB and
   Functions can read and write.
2. **OAuth with RSA 3072.** Login succeeds, and the `jwks_uri` advertised in
   api-mcp's authorization-server metadata returns a 3072-bit key.

Both were confirmed on a recreated environment. In the same check, a DAB update
that changed a `Production.Location` row's `ModifiedDate`, and the update that
restored it, each reached a Web PubSub client as a `database-changed` event on
`manufacturing-ops`. That event path is SQL Change Event Streaming →
Event Hubs → Functions `DatabaseChanges` → Web PubSub.

## Probe results

Public endpoints were probed from OpenSSL 3.5 with `openssl s_client`, using
`-tls1_2`, `-tls1_3`, and `-tls1_3 -groups X25519MLKEM768:X25519:P-256`. Azure
SQL is reachable only through its private endpoint, so it was not probed.

| Endpoint | TLS 1.2 | TLS 1.3 key exchange | Certificate |
|---|---|---|---|
| Function App | Rejected (`protocol version` alert) | Hybrid `X25519MLKEM768` | RSA 2048 |
| Static Web Apps (storefront) | Accepted | Hybrid `X25519MLKEM768` | RSA 2048 |
| Container Apps ingress (all five apps) | Accepted | Classical X25519; offering only ML-KEM fails | RSA 2048 |
| Event Hubs (443 and Kafka 9093) | Accepted | Classical P-256 | RSA 2048 |
| Web PubSub | Accepted | Classical P-256 | RSA 2048 |
| Key Vault | Accepted | Classical P-256 | RSA 2048 |

The negotiated group is chosen by the server, and these results can change
without a deployment as Azure updates its front ends. Re-probe before relying on
them.

## PQC roadmap

| Stage | Trigger | Action |
|---|---|---|
| Done | — | TLS 1.3 minimums where supported; hybrid ML-KEM on Function App and Static Web Apps ingress and Node 24 outbound; RSA 3072 signing; RS256 allowlists |
| Next | The .NET base images (Functions host, `mcr.microsoft.com/dotnet/aspnet`, DAB) ship OpenSSL 3.5 or later | Rebuild. .NET 10 then offers hybrid ML-KEM groups through the system OpenSSL with no code change; confirm with a TLS probe |
| Next | Container Apps, Storage, Event Hubs, Key Vault, Web PubSub or Azure SQL announce PQC key exchange or TLS 1.3 minimums | Adopt the setting in Bicep and update the inventory |
| Later | Key Vault ML-DSA keys reach general availability, and OpenIddict, Microsoft.IdentityModel and DAB can sign and validate ML-DSA or composite JWTs | Create an ML-DSA (or composite) signing key next to RSA, publish both in JWKS, add the new algorithm to each `ValidAlgorithms`, then remove RS256 |
| Later | Public CAs issue ML-DSA certificates and browsers trust them | Platform-managed certificates follow; no application change expected |

Re-check the platform documentation when any trigger may have happened, and update
this page.
