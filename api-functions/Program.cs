using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.ApplicationInsights;
using Azure.Identity;
using Azure.Core.Serialization;
using Azure.Storage.Queues;
using AddressFunctions.Services;
using api_functions.Services;
using ApiFunctions.Auth;
using Microsoft.OpenApi.Models;
using Azure.AI.Projects;
using Azure.AI.OpenAI;
using OpenTelemetry;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Logs;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddFilter("Azure", LogLevel.Warning);
builder.Logging.AddConsole(options =>
{
    options.FormatterName = "adventureworks-safe";
    options.LogToStandardErrorThreshold = LogLevel.Trace;
}).AddConsoleFormatter<AdventureWorks.Telemetry.SafeConsoleFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>();

#if AUTH_ASSURANCE_HOST
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["AzureWebJobsStorage:accountName"] = "offline",
    ["AzureWebJobsStorage:tableServiceUri"] = "https://offline.table.example.invalid",
    ["AzureWebJobsStorage:queueServiceUri"] = "https://offline.queue.example.invalid"
});
#endif

builder.ConfigureFunctionsWebApplication();

// ---- Functions OAuth resource server (validates api-mcp-issued JWT access tokens) ----
// Non-breaking by default: FunctionsOAuthOptions resolves to Disabled (pure passthrough) unless
// infra wires the issuer/audience AND sets FUNCTIONS_OAUTH_MODE=audit|enforced. The middleware
// keys per-route policy by the [Function] name and leaves anonymous/MCP-proxied tiers open.
var functionsOAuthOptions = FunctionsOAuthOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(functionsOAuthOptions);
builder.Services.AddSingleton<FunctionsAccessTokenValidator>();
builder.Services.AddScoped<ChatIdentityService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IOwnedCartService, OwnedCartService>();
builder.Services.AddSingleton<FunctionsAuthorizationMiddleware>();
#if AUTH_ASSURANCE_HOST
builder.UseMiddleware<AuthAssurance.HostEntryProbe>();
#endif
builder.UseMiddleware<api_functions.Functions.InvocationTraceMiddleware>();
builder.UseMiddleware<FunctionsAuthorizationMiddleware>();
#if AUTH_ASSURANCE_HOST
builder.UseMiddleware<AuthAssurance.HandlerEntryProbe>();
#endif

// SDK 3 owns worker export; Functions host owns entry requests. Extend that provider, never
// initialize a second Azure Monitor distro alongside it.
builder.Services.AddApplicationInsightsTelemetryWorkerService(options =>
{
    options.TracesPerSecond = 5;
    options.EnableTraceBasedLogsSampler = false;
});
builder.Services.AddOpenTelemetry().UseFunctionsWorkerDefaults()
    .ConfigureResource(resource => resource.AddService("api-functions")
        .AddAttributes(new Dictionary<string, object>
        {
            ["deployment.environment.name"] = builder.Configuration["AZURE_ENV_NAME"] ?? "unconfigured"
        }))
    .WithTracing(tracing => tracing.AddSource("AdventureWorks.GenAI", "AdventureWorks.BackgroundWork", "Azure.*", "OpenAI*", "Experimental.OpenAI*")
        .AddProcessor(new AdventureWorks.Telemetry.TelemetryPrivacyProcessor()))
    .WithMetrics(metrics => metrics.AddRuntimeInstrumentation()
        .AddMeter("AdventureWorks.GenAI", "AdventureWorks.BackgroundWork", "AdventureWorks.Telemetry"));
// Only explicit structured attributes are exported; arbitrary logging scopes can contain credentials.
builder.Services.Configure<OpenTelemetryLoggerOptions>(logging => logging.IncludeScopes = false);
builder.Services.ConfigureOpenTelemetryLoggerProvider(logging =>
    logging.AddProcessor(new AdventureWorks.Telemetry.TelemetryLogPrivacyProcessor()));
builder.Services.AddHostedService<AdventureWorks.Telemetry.ExporterDiagnostics>();
builder.Services.AddSingleton(sp => new AdventureWorks.Telemetry.SqlPrincipalTelemetry(
    sp.GetRequiredService<TelemetryClient>(),
    sp.GetRequiredService<ILogger<AdventureWorks.Telemetry.SqlPrincipalTelemetry>>(),
    "api-functions", builder.Configuration["SQL_CONNECTION_STRING"], builder.Configuration["AZURE_CLIENT_ID"]));
builder.Services.AddHostedService(sp => sp.GetRequiredService<AdventureWorks.Telemetry.SqlPrincipalTelemetry>());

// Configure JSON serialization to use camelCase for API responses  
builder.Services.Configure<WorkerOptions>(options =>
{
    var settings = System.Text.Json.JsonSerializerDefaults.Web;
    options.Serializer = new Azure.Core.Serialization.JsonObjectSerializer(
        new System.Text.Json.JsonSerializerOptions(settings)
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        });
});

// Configure DefaultAzureCredential for Azure SDK clients
// This will use: Azure CLI > Environment > Workload Identity > Managed Identity
// When AZURE_CLIENT_ID is set (user-assigned MI), it will use that specific identity
var managedIdentityClientId = builder.Configuration["AZURE_CLIENT_ID"];
var defaultCredential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
{
    ExcludeManagedIdentityCredential = false,
    ExcludeEnvironmentCredential = false,
    ManagedIdentityClientId = managedIdentityClientId // Use user-assigned MI when specified
});
builder.Services.AddSingleton(defaultCredential);
builder.Services.AddSingleton<MonitoringQueryService>();
builder.Services.AddSingleton<IMonitoringCaptureStore, TableMonitoringCaptureStore>();
builder.Services.AddSingleton<MonitoringCaptureService>();

// Register HttpClient (retained for services that still need it)
builder.Services.AddHttpClient();
builder.Services.AddAgentHttpClients();
builder.Services.AddScoped<BusinessReviewService>();
builder.Services.AddScoped<ReviewAgentClient>();
builder.Services.AddScoped<BusinessReviewEvidence>();
builder.Services.AddScoped(sp => new BusinessReviewMemory(sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<DefaultAzureCredential>()));
builder.Services.AddSingleton<DependencyHealthService>();

// Aspire SQL Client with automatic tracing and health checks
builder.AddSqlServerClient("SQL_CONNECTION_STRING");

// Aspire Blob Storage with observability (only if connection string is configured)
var storageConnectionString = builder.Configuration["AZURE_STORAGE_CONNECTION_STRING"];
if (!string.IsNullOrEmpty(storageConnectionString))
{
    builder.AddAzureBlobServiceClient("AZURE_STORAGE_CONNECTION_STRING");
    builder.AddAzureQueueServiceClient("AZURE_STORAGE_CONNECTION_STRING");
}

// Register custom services with connection string from configuration
builder.Services.AddScoped<IAddressService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new AddressService(connectionString);
});

// Register CustomerStatsService for global customer analytics (bypasses DAB 100-item pagination)
builder.Services.AddScoped<CustomerStatsService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new CustomerStatsService(connectionString);
});

builder.Services.AddScoped<ProductService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new ProductService(connectionString);
});

builder.Services.AddScoped<SpecialOfferService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new SpecialOfferService(connectionString);
});

builder.Services.AddScoped<ReviewService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.table.core.windows.net";
    return new ReviewService(connectionString, tableServiceUri, sp.GetRequiredService<WebPubSubService>());
});

// Register OrderService for MCP Server
builder.Services.AddScoped<OrderService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new OrderService(connectionString);
});

// Register ReceiptService for PDF receipt generation
builder.Services.AddScoped<ReceiptService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new ReceiptService(connectionString);
});
builder.Services.AddScoped<IReceiptAccessService>(sp => sp.GetRequiredService<ReceiptService>());
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var account = config["AzureWebJobsStorage:accountName"];
    var uri = config["AzureWebJobsStorage:blobServiceUri"]
        ?? (account is not null ? $"https://{account}.blob.core.windows.net"
            : throw new InvalidOperationException("AzureWebJobsStorage blob endpoint is not set"));
    return new Azure.Storage.Blobs.BlobServiceClient(
        new Uri(uri), sp.GetRequiredService<DefaultAzureCredential>())
        .GetBlobContainerClient("adventureworks-receipts");
});
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var account = config["AzureWebJobsStorage:accountName"];
    var uri = config["AzureWebJobsStorage:queueServiceUri"]
        ?? (account is not null ? $"https://{account}.queue.core.windows.net"
            : throw new InvalidOperationException("AzureWebJobsStorage queue endpoint is not set"));
    return new QueueServiceClient(new Uri(uri), sp.GetRequiredService<DefaultAzureCredential>(),
        new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 })
        .GetQueueClient("order-receipt-generation");
});
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var account = config["AzureWebJobsStorage:accountName"];
    var uri = config["AzureWebJobsStorage:queueServiceUri"]
        ?? (account is not null ? $"https://{account}.queue.core.windows.net"
            : throw new InvalidOperationException("AzureWebJobsStorage queue endpoint is not set"));
    return new VerifiedReviewsQueue(new QueueServiceClient(new Uri(uri), sp.GetRequiredService<DefaultAzureCredential>(),
        new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 })
        .GetQueueClient(VerifiedReviewsQueue.QueueName));
});

// Register PasswordService for password hashing and verification
builder.Services.AddScoped<PasswordService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new PasswordService(connectionString);
});
builder.Services.AddScoped<IPasswordService>(sp => sp.GetRequiredService<PasswordService>());

// Storefront password reset: hashed tokens in Person.PasswordResetToken and links built from the
// trusted storefront APP_URL setting (never from request Origin/Referer headers).
builder.Services.AddScoped<IPasswordResetStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new SqlPasswordResetStore(connectionString);
});
builder.Services.AddScoped<IPasswordResetNotifier, EmailPasswordResetNotifier>();
builder.Services.AddScoped(sp => new PasswordResetService(
    sp.GetRequiredService<IPasswordResetStore>(),
    sp.GetRequiredService<IPasswordResetNotifier>(),
    sp.GetRequiredService<IConfiguration>()["APP_URL"],
    sp.GetRequiredService<ILogger<PasswordResetService>>()));

// Storefront helpful-review votes: one row per person in Production.ProductReviewVote.
builder.Services.AddScoped<IReviewVoteStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new SqlReviewVoteStore(connectionString);
});

// Register ExchangeRateService for refreshing Sales.CurrencyRate from Frankfurter API
builder.Services.AddScoped<ExchangeRateService>(sp =>
{
    var configuration    = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
    var logger            = sp.GetRequiredService<ILogger<ExchangeRateService>>();
    return new ExchangeRateService(connectionString, httpClientFactory, logger);
});

// Register ReportingService for pre-aggregated SQL reporting (bypasses DAB 100-item pagination)
builder.Services.AddScoped<ReportingService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new ReportingService(connectionString);
});

// Register PdfReceiptGenerator for PDF receipt generation
builder.Services.AddScoped<PdfReceiptGenerator>();

// Register Azure AI Foundry Responses API client — singleton shared across all agent services.
// Invokes "kind: prompt" agents created in the new Foundry portal experience.
// Uses previous_response_id for multi-turn continuity and store:true for Foundry memory.
builder.Services.AddSingleton<FoundryAgentClient>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var credential = sp.GetRequiredService<DefaultAzureCredential>();
    var logger = sp.GetRequiredService<ILogger<FoundryAgentClient>>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();
    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
    var projectEndpoint = configuration["AI_FOUNDRY_PROJECT_ENDPOINT"]
        ?? throw new InvalidOperationException("AI_FOUNDRY_PROJECT_ENDPOINT environment variable is not set");

    // MCP tool URLs — used as fallback tool config when the managed identity
    // lacks "AIServices/agents/read" permission to fetch the agent definition dynamically.
    var mcpServiceUrl = configuration["MCP_SERVICE_URL"] ?? string.Empty;
    var apiUrl = configuration["API_URL"] ?? string.Empty;

    // Derive the DAB API origin (strip any path suffix like /graphql/) and append /mcp
    var dabMcpUrl = string.Empty;
    if (!string.IsNullOrEmpty(apiUrl))
    {
        if (Uri.TryCreate(apiUrl, UriKind.Absolute, out var apiUri))
            dabMcpUrl = $"{apiUri.Scheme}://{apiUri.Authority}/mcp";
    }

    // Model deployment name (falls back to "chat" which is the standard deployment)
    var modelDeployment = configuration["chatGptDeploymentName"] ?? "chat";

    var serviceTokenProvider = sp.GetRequiredService<McpServiceTokenProvider>();

    return new FoundryAgentClient(logger, telemetryClient, credential, projectEndpoint, httpClientFactory,
        mcpServiceUrl, dabMcpUrl, modelDeployment, serviceTokenProvider,
        Guid.TryParse(managedIdentityClientId, out var expectedClientId) ? expectedClientId : null,
        sp.GetRequiredService<MonitoringCaptureService>(),
        (configuration["FOUNDRY_REASONING_SUMMARY_DEPLOYMENTS"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal));
});

// Read-only Foundry evaluation/red-team results for the admin AI Quality page.
builder.Services.AddSingleton<AiQualityService>(sp => new AiQualityService(
    sp.GetRequiredService<DefaultAzureCredential>(), sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<ILogger<AiQualityService>>(), sp.GetRequiredService<IConfiguration>()["AI_FOUNDRY_PROJECT_ENDPOINT"]));

// Azure OpenAI Decisions API (gpt-6-luna) for typed choice gates; disabled when DECISION_DEPLOYMENT is empty.
builder.Services.AddSingleton<DecisionService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new DecisionService(sp.GetRequiredService<DefaultAzureCredential>(),
        sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<TelemetryClient>(),
        sp.GetRequiredService<ILogger<DecisionService>>(), configuration["AZURE_OPENAI_ENDPOINT"],
        configuration["DECISION_DEPLOYMENT"]);
});

// Backend service credential for api-mcp: exchanges the managed identity's Entra token for an
// MCP-resource token so AI agent tool calls without a delegated user token are authorized.
builder.Services.AddSingleton<McpServiceTokenProvider>(sp => new McpServiceTokenProvider(
    sp.GetRequiredService<DefaultAzureCredential>(),
    sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<ILogger<McpServiceTokenProvider>>(),
    sp.GetRequiredService<IConfiguration>()["MCP_SERVICE_URL"] ?? string.Empty));

// Register AI Agent Service for conversational AI backed by Azure AI Foundry
builder.Services.AddScoped<AIAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<AIAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new AIAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient,
        sp.GetRequiredService<DecisionService>());
});

// Register Product Content Agent Service for AI-powered product generation via Foundry
builder.Services.AddScoped<ProductContentAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<ProductContentAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new ProductContentAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

builder.Services.AddScoped<ManufacturingContentGroundingService>();
builder.Services.AddScoped<ManufacturingContentAgentService>();
builder.Services.AddScoped<ManufacturingDiagramService>();

// Register Cart Recovery Agent Service for abandoned-cart analysis via Foundry
builder.Services.AddScoped<CartRecoveryAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<CartRecoveryAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new CartRecoveryAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register ReviewAgentService — Foundry agent for verified-review generation.
builder.Services.AddScoped<ReviewAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<ReviewAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new ReviewAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register Promotion Agent Service for single-shot AI promotion generation via Foundry
builder.Services.AddScoped<PromotionAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<PromotionAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new PromotionAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient,
        sp.GetRequiredService<ProductService>());
});

// Register Translation Agent Service for AI translation via Foundry
builder.Services.AddScoped<TranslationAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<TranslationAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new TranslationAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register Review Batch Agent Service for batch review generation and replies via Foundry
builder.Services.AddScoped<ReviewBatchAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<ReviewBatchAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new ReviewBatchAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register Review Analysis Agent Service for sentiment analysis and moderation via Foundry
builder.Services.AddScoped<ReviewAnalysisAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<ReviewAnalysisAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new ReviewAnalysisAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register Email Content Agent Service for AI email generation via Foundry
builder.Services.AddScoped<EmailContentAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<EmailContentAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new EmailContentAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register Catalog Suggestion Agent Service for AI category/subcategory suggestions via Foundry
builder.Services.AddScoped<CatalogSuggestionAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<CatalogSuggestionAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new CatalogSuggestionAgentService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register HelpMeChoose Service for the AI-powered product-advisor wizard
builder.Services.AddScoped<HelpMeChooseService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<HelpMeChooseService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();

    return new HelpMeChooseService(
        logger,
        configuration,
        foundryClient,
        telemetryClient);
});

// Register WorkOrderSimulationService for the manufacturing simulation engine
builder.Services.AddScoped<WorkOrderSimulationService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.table.core.windows.net";
    var simulationTimeScale = double.TryParse(configuration["SIMULATION_TIME_SCALE_FACTOR"], out var scale) ? scale : 60.0;
    var defaultScrapRate    = double.TryParse(configuration["SIMULATION_SCRAP_RATE"],        out var rate)  ? rate  : 0.05;
    var logger    = sp.GetRequiredService<ILogger<WorkOrderSimulationService>>();
    var bank      = sp.GetRequiredService<BankService>();
    var warehouse = sp.GetRequiredService<WarehouseService>();
    return new WorkOrderSimulationService(connectionString, tableServiceUri, simulationTimeScale, defaultScrapRate, logger, bank, warehouse, sp.GetRequiredService<WebPubSubService>());
});
builder.Services.AddScoped<IWorkOrderShortageCleanup>(sp =>
    sp.GetRequiredService<WorkOrderSimulationService>());

// Register SupplyChainService for the procurement simulation
builder.Services.AddScoped<SupplyChainService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.table.core.windows.net";
    var simulationTimeScale = double.TryParse(configuration["SIMULATION_TIME_SCALE_FACTOR"], out var scSupply) ? scSupply : 60.0;
    var supplyChainSpeedMultiplier = double.TryParse(configuration["SUPPLY_CHAIN_SPEED_MULTIPLIER"], out var scMultiplier) ? scMultiplier : 15.0;
    var logger    = sp.GetRequiredService<ILogger<SupplyChainService>>();
    var telemetry = sp.GetRequiredService<TelemetryClient>();
    var bank      = sp.GetRequiredService<BankService>();
    var warehouse = sp.GetRequiredService<WarehouseService>();
    return new SupplyChainService(connectionString, tableServiceUri, simulationTimeScale, supplyChainSpeedMultiplier, logger, telemetry, bank, warehouse, sp.GetRequiredService<WebPubSubService>());
});

// Register ManufacturingPlanningService for planning intelligence endpoints
builder.Services.AddScoped<ManufacturingPlanningService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var logger = sp.GetRequiredService<ILogger<ManufacturingPlanningService>>();
    return new ManufacturingPlanningService(connectionString, logger);
});

// Register WorkforceService — sources HumanResources data for manufacturing operator assignment
builder.Services.AddScoped<WorkforceService>(sp =>
{
    var configuration  = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.table.core.windows.net";
    var logger = sp.GetRequiredService<ILogger<WorkforceService>>();
    return new WorkforceService(connectionString, tableServiceUri, logger, sp.GetRequiredService<WebPubSubService>());
});

// Register WarehouseService — always-on, event-driven warehouse simulation
// Responds to Store/Retrieve/Receive ops enqueued by manufacturing, order pipeline, and supply chain.
builder.Services.AddScoped<WarehouseService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.table.core.windows.net";
    var queueServiceUri = configuration["AzureWebJobsStorage:queueEndpoint"]
        ?? $"https://{configuration["AzureWebJobsStorage:accountName"]}.queue.core.windows.net";
    var bank   = sp.GetRequiredService<BankService>();
    var logger = sp.GetRequiredService<ILogger<WarehouseService>>();
    return new WarehouseService(connectionString, tableServiceUri, queueServiceUri, bank, logger, sp.GetRequiredService<WebPubSubService>());
});

// Register ShoppingSimulatorService — manages Shopping Simulator state, queue depth, and
builder.Services.AddScoped<ActivityHistoryService>();
builder.Services.AddSingleton(sp => new ModelPricingService(sp.GetRequiredService<IHttpClientFactory>(),
    sp.GetRequiredService<DefaultAzureCredential>(), sp.GetRequiredService<IConfiguration>()["AI_FOUNDRY_PROJECT_ENDPOINT"],
    sp.GetRequiredService<ILogger<ModelPricingService>>()));
builder.Services.AddSingleton(sp => new CatalogNameService(sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"],
    sp.GetRequiredService<ILogger<CatalogNameService>>()));
// the cached top-spender list used by the timer-driven order injection function.
builder.Services.AddScoped<ShoppingSimulatorService>(sp =>
{
    var configuration    = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var accountName      = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri  = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    var queueServiceUri  = configuration["AzureWebJobsStorage:queueServiceUri"]
        ?? $"https://{accountName}.queue.core.windows.net";
    var logger = sp.GetRequiredService<ILogger<ShoppingSimulatorService>>();
    return new ShoppingSimulatorService(connectionString, tableServiceUri, queueServiceUri, logger, sp.GetRequiredService<WebPubSubService>());
});

// Register OrderGenerationService for SQL write operations during AI order generation
builder.Services.AddScoped<OrderGenerationService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new OrderGenerationService(connectionString, sp.GetRequiredService<ILogger<OrderGenerationService>>());
});

builder.Services.AddScoped<IOrderDetailService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new OrderDetailService(connectionString);
});
builder.Services.AddScoped<ICheckoutStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new SqlCheckoutStore(connectionString);
});
builder.Services.AddScoped<ICheckoutService, CheckoutService>();
builder.Services.AddScoped<IOrderCancellationService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new OrderCancellationService(connectionString);
});

builder.Services.AddScoped<IPaymentMethodService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new PaymentMethodService(connectionString);
});

// Register manufacturing agent infrastructure (hosted Foundry agent).
// Orders are now queued to manufacturing-agent-queue; the queue trigger invokes the hosted agent.
builder.Services.AddScoped<ManufacturingAgentConfigService>(sp =>
    new ManufacturingAgentConfigService(sp.GetRequiredService<ILogger<ManufacturingAgentConfigService>>(), sp.GetRequiredService<WebPubSubService>()));

builder.Services.AddScoped<AutoPromotionConfigService>(sp =>
    new AutoPromotionConfigService(sp.GetRequiredService<ILogger<AutoPromotionConfigService>>(), sp.GetRequiredService<WebPubSubService>()));

builder.Services.AddScoped<ManufacturingProposalService>(sp =>
    new ManufacturingProposalService(sp.GetRequiredService<ILogger<ManufacturingProposalService>>(), sp.GetRequiredService<WebPubSubService>()));

builder.Services.AddScoped<ManufacturingAgentRunService>(sp =>
{
    var configuration   = sp.GetRequiredService<IConfiguration>();
    var accountName     = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    var queueServiceUri = configuration["AzureWebJobsStorage:queueServiceUri"]
        ?? $"https://{accountName}.queue.core.windows.net";
    var logger = sp.GetRequiredService<ILogger<ManufacturingAgentRunService>>();
    return new ManufacturingAgentRunService(logger, tableServiceUri, queueServiceUri, sp.GetRequiredService<WebPubSubService>());
});

// Post-checkout order processing driven by SQL Change Event Streaming (DatabaseChanges trigger).
builder.Services.AddSingleton<IOrderPlacementLedger>(sp =>
{
    var configuration   = sp.GetRequiredService<IConfiguration>();
    var accountName     = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    return new TableOrderPlacementLedger(tableServiceUri);
});
builder.Services.AddScoped<OrderPlacedProcessor>();

// Register OrderGenerationAgentService: AI+Foundry orchestration for order generation wizard
builder.Services.AddScoped<OrderGenerationAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<OrderGenerationAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();
    var orderGenService = sp.GetRequiredService<OrderGenerationService>();
    var receiptService = sp.GetRequiredService<ReceiptService>();
    var pdfGenerator = sp.GetRequiredService<PdfReceiptGenerator>();

    return new OrderGenerationAgentService(
        logger,
        configuration,
        telemetryClient,
        orderGenService,
        receiptService,
        pdfGenerator,
        foundryClient,
        sp.GetRequiredService<ICheckoutService>());
});

// Register CustomerGenerationAgentService: AI+Foundry orchestration for customer generation
builder.Services.AddScoped<CustomerGenerationAgentService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var logger = sp.GetRequiredService<ILogger<CustomerGenerationAgentService>>();
    var foundryClient = sp.GetRequiredService<FoundryAgentClient>();
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();
    var orderGenService = sp.GetRequiredService<OrderGenerationService>();

    return new CustomerGenerationAgentService(
        logger,
        configuration,
        telemetryClient,
        orderGenService,
        foundryClient);
});

// Register OrderPipelineConfigService for order processing timing configuration
builder.Services.AddScoped<OrderPipelineConfigService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<OrderPipelineConfigService>>();
    return new OrderPipelineConfigService(logger, sp.GetRequiredService<WebPubSubService>());
});

// Register BankService — company cash ledger in the Finance SQL schema
builder.Services.AddScoped<BankService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new BankService(connectionString, sp.GetRequiredService<ILogger<BankService>>(), sp.GetRequiredService<TelemetryClient>());
});

builder.Services.AddScoped<FinanceReportingService>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new FinanceReportingService(connectionString);
});

builder.Services.AddScoped<FinanceAnalyticsService>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new FinanceAnalyticsService(connectionString);
});

builder.Services.AddScoped<FinanceActionService>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new FinanceActionService(connectionString, sp.GetService<WebPubSubService>(),
        sp.GetRequiredService<ILogger<FinanceActionService>>());
});

// People (HR) domain services: directory, timekeeping, time off, roster, staffing coverage,
// compensation, recruiting and payroll runs (People schema, seed-job AdventureWorks-People.sql).
static string PeopleSqlConnection(IServiceProvider sp) =>
    sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
// No-op default; the AI HR Assistant registers the real IPeopleAgentEnqueuer below (last registration wins).
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddScoped<IPeopleAgentEnqueuer, NoOpPeopleAgentEnqueuer>(builder.Services);
builder.Services.AddScoped<StaffingCoverageService>(sp =>
    new StaffingCoverageService(PeopleSqlConnection(sp), sp.GetRequiredService<ILogger<StaffingCoverageService>>()));
builder.Services.AddScoped<PeopleDirectoryService>(sp =>
    new PeopleDirectoryService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<StaffingCoverageService>(),
        sp.GetRequiredService<ILogger<PeopleDirectoryService>>()));
builder.Services.AddScoped<TimekeepingService>(sp =>
    new TimekeepingService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<ILogger<TimekeepingService>>()));
builder.Services.AddScoped<TimeOffService>(sp =>
    new TimeOffService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<StaffingCoverageService>(),
        sp.GetService<IPeopleAgentEnqueuer>(), sp.GetRequiredService<ILogger<TimeOffService>>()));
builder.Services.AddScoped<RosterService>(sp =>
    new RosterService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<StaffingCoverageService>(),
        sp.GetService<IPeopleAgentEnqueuer>(), sp.GetRequiredService<ILogger<RosterService>>()));
builder.Services.AddScoped<CompensationService>(sp =>
    new CompensationService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<ILogger<CompensationService>>()));
builder.Services.AddScoped<RecruitingService>(sp =>
    new RecruitingService(PeopleSqlConnection(sp), sp.GetRequiredService<ILogger<RecruitingService>>()));
builder.Services.AddScoped<PayrollRunService>(sp =>
    new PayrollRunService(PeopleSqlConnection(sp), sp.GetService<WebPubSubService>(), sp.GetRequiredService<BankService>(),
        sp.GetRequiredService<ILogger<PayrollRunService>>()));

// AI Finance Manager (hosted Foundry agent). Reviews are queued on finance-agent-queue by the
// DatabaseChanges Finance.Account trigger or a manual run; the queue trigger invokes the hosted agent.
builder.Services.AddScoped<FinanceAgentConfigService>(sp =>
    new FinanceAgentConfigService(sp.GetRequiredService<ILogger<FinanceAgentConfigService>>(), sp.GetRequiredService<WebPubSubService>()));
builder.Services.AddScoped<FinanceProposalService>(sp =>
    new FinanceProposalService(sp.GetRequiredService<ILogger<FinanceProposalService>>(), sp.GetRequiredService<WebPubSubService>()));
builder.Services.AddScoped<FinanceAgentRunService>(sp =>
{
    var configuration   = sp.GetRequiredService<IConfiguration>();
    var accountName     = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    var queueServiceUri = configuration["AzureWebJobsStorage:queueServiceUri"]
        ?? $"https://{accountName}.queue.core.windows.net";
    return new FinanceAgentRunService(sp.GetRequiredService<ILogger<FinanceAgentRunService>>(),
        tableServiceUri, queueServiceUri, sp.GetRequiredService<WebPubSubService>());
});
builder.Services.AddScoped<IFinanceAgentTrigger>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    return new FinanceAgentTrigger(connectionString, sp.GetRequiredService<FinanceAgentConfigService>(),
        sp.GetRequiredService<FinanceAgentRunService>(), sp.GetRequiredService<ILogger<FinanceAgentTrigger>>());
});

// AI HR Assistant (hosted Foundry agent "people-agent"). Runs are queued on people-agent-queue by
// PeopleAgentTrigger (the real IPeopleAgentEnqueuer), a manual run or a Finance hand-off.
builder.Services.AddScoped<PeopleAgentConfigService>(sp =>
    new PeopleAgentConfigService(sp.GetRequiredService<ILogger<PeopleAgentConfigService>>(), sp.GetRequiredService<WebPubSubService>()));
builder.Services.AddScoped<PeopleProposalService>(sp =>
    new PeopleProposalService(sp.GetRequiredService<ILogger<PeopleProposalService>>(), sp.GetRequiredService<WebPubSubService>()));
builder.Services.AddScoped<PeopleAgentRunService>(sp =>
{
    var configuration   = sp.GetRequiredService<IConfiguration>();
    var accountName     = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    var queueServiceUri = configuration["AzureWebJobsStorage:queueServiceUri"]
        ?? $"https://{accountName}.queue.core.windows.net";
    return new PeopleAgentRunService(sp.GetRequiredService<ILogger<PeopleAgentRunService>>(),
        tableServiceUri, queueServiceUri, sp.GetRequiredService<WebPubSubService>());
});
builder.Services.AddScoped<PeopleAgentTrigger>();
// Must stay registered after any NoOpPeopleAgentEnqueuer registration: the last IPeopleAgentEnqueuer wins.
builder.Services.AddScoped<IPeopleAgentEnqueuer>(sp => sp.GetRequiredService<PeopleAgentTrigger>());
builder.Services.AddScoped<IPeopleAgentActions>(sp =>
{
    var connectionString = sp.GetRequiredService<IConfiguration>()["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var webPubSub = sp.GetService<WebPubSubService>();
    var coverage = sp.GetService<StaffingCoverageService>()
        ?? new StaffingCoverageService(connectionString, sp.GetRequiredService<ILogger<StaffingCoverageService>>());
    var enqueuer = sp.GetService<IPeopleAgentEnqueuer>();
    return new PeopleAgentActions(connectionString,
        sp.GetService<RosterService>()
            ?? new RosterService(connectionString, webPubSub, coverage, enqueuer, sp.GetRequiredService<ILogger<RosterService>>()),
        sp.GetService<TimekeepingService>()
            ?? new TimekeepingService(connectionString, webPubSub, sp.GetRequiredService<ILogger<TimekeepingService>>()),
        sp.GetService<TimeOffService>()
            ?? new TimeOffService(connectionString, webPubSub, coverage, enqueuer, sp.GetRequiredService<ILogger<TimeOffService>>()),
        coverage,
        sp.GetService<CompensationService>()
            ?? new CompensationService(connectionString, webPubSub, sp.GetRequiredService<ILogger<CompensationService>>()),
        sp.GetRequiredService<ILogger<PeopleAgentActions>>());
});

// Agent-to-agent hand-offs (awAgentHandoffs) between the AI Finance Manager and the AI HR Assistant.
builder.Services.AddScoped<IAgentHandoffTargets, AgentHandoffTargets>();
builder.Services.AddScoped<AgentHandoffService>(sp =>
    new AgentHandoffService(sp.GetRequiredService<ILogger<AgentHandoffService>>(), sp.GetService<WebPubSubService>(),
        sp.GetRequiredService<IAgentHandoffTargets>()));
builder.Services.AddScoped<AgentHandoffFlows>();

// Register AIService with Azure OpenAI endpoint
builder.Services.AddScoped<AIService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var endpoint = configuration["AZURE_OPENAI_ENDPOINT"]
        ?? throw new InvalidOperationException("AZURE_OPENAI_ENDPOINT environment variable is not set");
    var telemetryClient = sp.GetRequiredService<TelemetryClient>();
    return new AIService(endpoint, sp.GetRequiredService<ILogger<AIService>>(), telemetryClient,
        configuration["AI_IMAGE_DEPLOYMENT_NAME"]);
});

// Cost protection for the anonymous storefront AI routes (helpme/*, search/semantic, search/suggestions).
builder.Services.AddSingleton<AiRateLimitService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var accountName = configuration["AzureWebJobsStorage:accountName"] ?? string.Empty;
    var tableServiceUri = configuration["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{accountName}.table.core.windows.net";
    var table = AiRateLimitService.CreateTableClient(tableServiceUri, new DefaultAzureCredential());
    return new AiRateLimitService(
        new TableAiRateLimitCounterStore(table),
        AiRateLimitOptions.FromConfiguration(configuration),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<AiRateLimitService>>());
});

// Register EmailService for sending emails via Azure Communication Services
builder.Services.AddScoped<EmailService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var connectionString = configuration["SQL_CONNECTION_STRING"]
        ?? throw new InvalidOperationException("SQL_CONNECTION_STRING environment variable is not set");
    var communicationServiceEndpoint = configuration["COMMUNICATION_SERVICE_ENDPOINT"]
        ?? throw new InvalidOperationException("COMMUNICATION_SERVICE_ENDPOINT environment variable is not set");
    var emailSenderDomain = configuration["EMAIL_SENDER_DOMAIN"]
        ?? throw new InvalidOperationException("EMAIL_SENDER_DOMAIN environment variable is not set");

    // Storage account is optional - only needed when sending attachments
    // Try configuration first, then fall back to environment variable
    var storageAccountName = configuration["AzureWebJobsStorage__accountName"]
        ?? Environment.GetEnvironmentVariable("AzureWebJobsStorage__accountName");

    var logger = sp.GetRequiredService<ILogger<EmailService>>();
    if (string.IsNullOrEmpty(storageAccountName))
    {
        logger.LogWarning("AzureWebJobsStorage__accountName not found in configuration or environment. Email attachments will not work.");
    }
    else
    {
        logger.LogInformation("EmailService initialized with storage account: {StorageAccountName}", storageAccountName);
    }

    return new EmailService(
        connectionString,
        communicationServiceEndpoint,
        emailSenderDomain,
        storageAccountName,
        sp.GetRequiredService<ILogger<EmailService>>());
});

// Register WebPubSubService for real-time push notifications to browser clients
builder.Services.AddSingleton<WebPubSubService>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var hostName = configuration["WEB_PUBSUB_HOST_NAME"];
    var credential = sp.GetRequiredService<DefaultAzureCredential>();
    var logger = sp.GetRequiredService<ILogger<WebPubSubService>>();
    return new WebPubSubService(hostName, credential, logger);
});

var app = builder.Build();

// Verify that all expected storage resources exist (provisioned by infra/modules/storage.bicep via azd up).
// Logs warnings to App Insights for any missing resource but does not block startup.
var config = app.Services.GetRequiredService<IConfiguration>();
var storageAccountName = config["AzureWebJobsStorage:accountName"];
if (!string.IsNullOrEmpty(storageAccountName))
{
    var startupLogger = app.Services.GetRequiredService<ILogger<Program>>();
    var credential = new DefaultAzureCredential();

    var queueUri = config["AzureWebJobsStorage:queueServiceUri"]
        ?? $"https://{storageAccountName}.queue.core.windows.net";
    var tableUri = config["AzureWebJobsStorage:tableServiceUri"]
        ?? $"https://{storageAccountName}.table.core.windows.net";
    var blobUri = config["AzureWebJobsStorage:blobServiceUri"]
        ?? $"https://{storageAccountName}.blob.core.windows.net";

    var queueSvc = new Azure.Storage.Queues.QueueServiceClient(new Uri(queueUri), credential);
    var tableSvc = new Azure.Data.Tables.TableServiceClient(new Uri(tableUri), credential);
    var blobSvc  = new Azure.Storage.Blobs.BlobServiceClient(new Uri(blobUri), credential);

    var expectedQueues = DependencyHealthService.ApplicationQueues;
    var expectedTables = DependencyHealthService.ApplicationTables;
    var expectedContainers = DependencyHealthService.ApplicationContainers;

    // Only a 404 means a resource is missing; other failures (e.g. RBAC) are reported as check failures.
    void LogStorageCheckFailure(string kind, string name, Exception error)
    {
        if (error is Azure.RequestFailedException { Status: 404 })
            startupLogger.LogWarning("Missing storage {Kind} '{Name}' — run 'azd provision' to create infrastructure", kind, name);
        else
            startupLogger.LogWarning("Storage {Kind} '{Name}' check failed (status {Status}); the resource was not verified",
                kind, name, (error as Azure.RequestFailedException)?.Status.ToString() ?? error.GetType().Name);
    }

    foreach (var q in expectedQueues)
    {
        try { await queueSvc.GetQueueClient(q).GetPropertiesAsync(); }
        catch (Exception error) { LogStorageCheckFailure("queue", q, error); }
    }
    foreach (var t in expectedTables)
    {
        // Matches the readiness probe: a one-row read needs only the table data role, unlike Get Table ACL.
        try
        {
            await using var pages = tableSvc.GetTableClient(t)
                .QueryAsync<Azure.Data.Tables.TableEntity>(maxPerPage: 1, select: ["PartitionKey"])
                .AsPages().GetAsyncEnumerator();
            await pages.MoveNextAsync();
        }
        catch (Exception error) { LogStorageCheckFailure("table", t, error); }
    }
    foreach (var c in expectedContainers)
    {
        try { await blobSvc.GetBlobContainerClient(c).GetPropertiesAsync(); }
        catch (Exception error) { LogStorageCheckFailure("blob container", c, error); }
    }
}

await app.RunAsync();
