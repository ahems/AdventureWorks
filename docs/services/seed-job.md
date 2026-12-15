---
title: Database seed job
summary: How the PowerShell Container Apps job creates the AdventureWorks schema, loads sample, AI-generated and image data, provisions Change Event Streaming, grants the runtime identity database access, and reports progress.
audience: [developer, operator, ai-agent]
components: [seed-job, infra, scripts, api-functions]
related:
  - docs/operations/deployment.md
  - docs/operations/seed-data-generation.md
  - docs/architecture/data-stores.md
  - docs/features/monitoring/HEALTH_DIAGNOSTICS.md
  - seed-job/README.md
---

# Database seed job

The seed job builds and loads the AdventureWorks database for each new demo environment. It is an Azure Container Apps job (`av-seed-job-*`) that runs the PowerShell script [`seed-job/seed-database.ps1`](../../seed-job/seed-database.ps1). It is not an azd service; the `postprovision` hook builds and starts it.

For full operator detail, including overlay imports and verification commands, see the [seed job README](../../seed-job/README.md).

## How it runs

```mermaid
flowchart LR
    A["postprovision.sh"] --> B["git lfs pull"]
    B --> C["az acr build seed-job:latest"]
    C --> D["Update job image; set SEED_SKIP_EXISTING=true"]
    D --> E["seed-job-execution.sh starts the job (no wait)"]
    E --> F["seed-database.ps1 in the job container"]
    F --> G["Azure SQL (private endpoint)"]
    F --> H["/logs on the seed-job-logs file share"]
    H --> I["Functions GET /api/seed/status"]
    I --> J["Storefront /health page"]
```

- The image is based on `mcr.microsoft.com/azure-powershell` and is built in ACR by `postprovision.sh` in the background while other setup continues.
- The image adds the pinned `SqlServer` PowerShell module for Microsoft.Data.SqlClient, so the seed connects with `Encrypt=Strict` (TDS 8.0), which Azure SQL's TLS 1.3 minimum requires. See [Transport security and PQC readiness](../architecture/transport-and-crypto.md).
- [`seed-job-execution.sh`](../../scripts/hooks/seed-job-execution.sh) starts an execution and returns. `azd up` does not wait for seeding to finish, so the site may be unavailable or incomplete until it does.
- A failure to build, update or start the job fails the hook. Failures during seeding appear in the job logs and on the `/health` page, not in the `azd up` result.

## Identity and access

- The job uses its own **seed managed identity** (`av-seed-identity-*`). Bicep makes it the server's Microsoft Entra administrator, and it pulls the image from ACR.
- It reaches SQL through the Container Apps private network; public SQL access is never needed.
- [`RuntimeDatabaseAccess.psm1`](../../seed-job/RuntimeDatabaseAccess.psm1) creates the runtime identity's database user from its client ID (`CREATE USER ... WITH SID = ..., TYPE = E`, no Microsoft Graph lookup) and grants:
  - `db_datareader`, `db_datawriter` and `EXECUTE`;
  - `REFERENCES` and `VIEW DEFINITION` on the manufacturing instructions XML schema collection;
  - object-level `VIEW DEFINITION` on tables with default or computed columns, so DAB sees server defaults.

## What a full seed does

On an empty database, the job:

1. Drops any existing user objects and runs [`AdventureWorks.sql`](../../seed-job/sql/AdventureWorks.sql) and [`AdventureWorks-AI.sql`](../../seed-job/sql/AdventureWorks-AI.sql) to create the schema, including `VECTOR(1536)` embedding columns and search views.
2. Uploads the product images in [`seed-job/images/`](../../seed-job/images/) (1,770 PNG files) to `Production.ProductPhoto`.
3. Bulk-loads 88 CSV-to-table batches from [`seed-job/sql/`](../../seed-job/sql/): the original AdventureWorks data plus AI-generated reviews, descriptions, translations, embeddings, warehouse staff, purchasing and production data.
4. Imports the approved manufacturing instruction and illustration overlays ([`ManufacturingOverlays.psm1`](../../seed-job/ManufacturingOverlays.psm1)).
5. Creates the demo sign-ins used by [authenticated scripts](../testing/AZURE_AUTHENTICATED_SCRIPTS.md) (Ken, `executive-admin`; Jean, `it-admin`; Wendy, `finance-admin`; and Peter, `manufacturing-engineer`).
6. Shifts order and history dates forward so the data looks current.
7. Creates the `Finance` cash-ledger schema ([`AdventureWorks-Finance-AI.sql`](../../seed-job/sql/AdventureWorks-Finance-AI.sql)) and runs `Finance.usp_SeedOpeningBalance` to set the opening balance. See [cash ledger](../features/finance/cash-ledger.md).
8. Enables Azure SQL Change Event Streaming ([`change-event-streaming.sql`](../../seed-job/sql/change-event-streaming.sql)) so changes on 24 tables, including new `Sales.SalesOrderHeader` rows for order processing, stream to the `sql-changes` Event Hub. It runs after the data load, so seeded rows are never streamed.
9. Creates the guest-cart schema and applies the runtime identity grants.

Change Event Streaming setup is idempotent: it creates a database master key and the `SqlChangesEventHubCredential` managed-identity credential if missing, then fails closed unless every table is enrolled in the `RealtimeNotifications` stream group. It reads `SQL_CHANGES_EVENT_HUB_NAMESPACE` and `SQL_CHANGES_EVENT_HUB`. See [Web PubSub events](../reference/webpubsub-events.md) for the streamed tables and [data stores](../architecture/data-stores.md) for the schema.

### Existing databases

The job sets `SEED_SKIP_EXISTING=true`. If the core tables (`ProductModel`, `Product`, `Person` and `SalesOrderHeader`) already contain data, the job keeps the data and only applies the guest-cart schema, finance ledger schema, manufacturing overlays, Change Event Streaming and runtime grants. If only some of them contain data, it stops with an error instead of wiping anything.

### Targeted modes

`seed-database.ps1` also accepts `-ManufacturingOverlaysOnly` (optionally with `-VerifyOnly`), `-RealtimeNotificationsOnly` (verifies the finance ledger schema and re-applies Change Event Streaming) and `-GuestCartsOnly`. They are used for tests and content publication. Schema or seed changes for the demo go into the full seed and reach Azure through a recreated environment; do not run targeted modes to repair a deployed environment.

## Hosting

| Setting | Value |
|---|---|
| Resource | Container Apps job ([`aca-seed-job.bicep`](../../infra/modules/aca-seed-job.bicep)) |
| Size | 2 CPU, 4 Gi |
| Trigger | Manual |
| Timeout | 2,000 seconds per execution, no retries |
| Logs | `/logs/seed-<timestamp>.log` on the `seed-job-logs` Azure Files share, mounted with the environment's managed identity (preview SMB OAuth mount) |
| Telemetry | Sparse lifecycle and `Sql.SessionPrincipal` events from [`SeedTelemetry.psm1`](../../seed-job/SeedTelemetry.psm1), with console/system-log fallback |

Settings are listed in [environment variables](../reference/environment-variables.md#seed-job-seed-job).

## Monitoring

- Open the storefront `/health` page. It reads the latest log through `GET /api/seed/status` and shows whether the job is running, finished or failed.
- List executions with the Azure CLI:

```bash
az containerapp job execution list \
  --name "$(azd env get-value SERVICE_SEED_JOB_NAME --no-prompt)" \
  --resource-group "$(azd env get-value AZURE_RESOURCE_GROUP --no-prompt)" \
  --output table
```

- Query Application Insights (cloud role `seed-job`). Each run uses one operation ID and sends two custom events:
  - `Sql.SessionPrincipal`, sent after the SQL connection opens. It has scope `seed:<mode>` and compares the SQL principal with the seed identity's `AZURE_CLIENT_ID` (as hashes only), so `PrincipalMatch = match` confirms the job connected as the seed identity.
  - `Seed.Started` after telemetry initialization; `Seed.Stage` once per fixed stage (modules, configuration, SQL and data); terminal `Seed.Completed` on success or `Seed.Failed` on failure. They share one operation ID and carry categorical stage/mode/outcome, duration and script hash, never exception text or row data. Sends have a two-second deadline and one fixed export-failure diagnostic per run. Failures before module initialization still rely on console/system logs and execution status; absent telemetry cannot prove success.

  Telemetry is turned off when `APPLICATIONINSIGHTS_CONNECTION_STRING` is missing or invalid. Send failures are ignored and never change the seed result. No SQL text, connection strings, tokens or row data are sent. The [monitoring](../operations/monitoring.md#diagnostic-queries) page has a KQL query for seed runs.

See [health diagnostics](../features/monitoring/HEALTH_DIAGNOSTICS.md) and [monitoring](../operations/monitoring.md).

## Changing seed data

- Edit the SQL or CSV files in `seed-job/sql/`, or the image set in `seed-job/images/`. The product PNGs and the four large AI datasets (gzip-compressed `*.csv.gz`, such as `ProductNames-ai.csv.gz`) are stored with Git LFS, which `postprovision.sh` pulls before building the image. The loader reads `.csv.gz` transparently, and AI CSVs are loaded with one staged set-based upsert per file (falling back to row-by-row inserts if that fails). An image build from an un-pulled clone logs that the PNGs are LFS pointers and skips the upload instead of storing them.
- Many CSV files are produced by one-off scripts; see [seed data generation](../operations/seed-data-generation.md) and the [scripts reference](../reference/scripts.md).
- Seed changes take effect in a new environment. Ask the environment owner to recreate the demo; do not run seed or grant repairs against a deployed database.

## Tests

[`seed-job/tests/`](../../seed-job/tests/) contains Pester tests (`Test-SeedLifecycle.ps1`, `Test-RuntimeDatabaseAccess.ps1`, `Test-ManufacturingOverlays.ps1`, `Test-SeedTelemetry.ps1`) and Python tests (`test_seed_deployment.py`, `test_seed_log_mount.py`, `test_foundry_dependencies.py`).
