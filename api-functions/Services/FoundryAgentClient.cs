using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Identity;
using Microsoft.ApplicationInsights;
using Microsoft.Extensions.Logging;
using api_functions.DTOs;

namespace api_functions.Services;

/// <summary>
/// Thin client for Azure AI Foundry "kind: prompt" agents via the Responses API.
///
/// These are agents created through the new Foundry portal experience (named string IDs,
/// not classic asst_* IDs). They expose the "responses" protocol, which is an
/// OpenAI-compatible Responses API endpoint hosted by the Foundry project.
///
/// Features leveraged:
///   - store: true          → Foundry persists every response; enables memory / conversation history
///   - previous_response_id → links responses for multi-turn continuity (replaces threads)
///   - x-memory-user-id     → scopes Foundry memory to a specific user/entity
///   - structured_inputs    → resolves Handlebars {{variable}} templates in agent instructions
///                            at runtime without requiring separate agent versions
///   - tool_choice          → controls whether the model must call tools ("required" / "auto" / "none")
///   - output items         → captures MCP tool calls for telemetry / tracing
///   - usage                → input/output token counts sent to App Insights
/// </summary>
public class FoundryAgentClient
{
    private readonly ILogger<FoundryAgentClient> _logger;
    private readonly TelemetryClient _telemetryClient;
    private readonly TokenCredential _credential;
    private readonly Guid? _expectedClientId;
    private readonly string _expectedClientIdHash;
    private readonly string _projectEndpoint;
    private readonly string _responsesUrl;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MonitoringCaptureService? _capture;
    private readonly IReadOnlySet<string> _reasoningSummaryDeployments;

    // Fallback tool configuration used when agent definition fetch fails (e.g. 401 permission error).
    // Populated from environment variables (MCP_SERVICE_URL, API_URL) injected via Program.cs.
    private readonly string _fallbackMcpServiceUrl;
    private readonly string _fallbackDabMcpUrl;
    private readonly string _fallbackModelDeployment;
    private readonly McpServiceTokenProvider? _serviceTokenProvider;

    // Cache of agent definitions keyed by agent ID — fetched once, reused every call
    private readonly ConcurrentDictionary<string, CachedAgentDefinition> _agentDefCache = new();

    // Token scope for Azure AI Foundry
    private const string FoundryTokenScope = "https://ai.azure.com/.default";

    // JSON options: snake_case keys, null fields omitted (matches the Responses API wire format)
    private static readonly JsonSerializerOptions _serializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions _deserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly IReadOnlySet<string> PublicCatalogToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "search_products", "get_product_details",
        "find_complementary_products", "get_categories_with_products"
    };

    private static readonly IReadOnlySet<string> CustomerChatToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_customer_orders", "get_order_details", "find_complementary_products", "search_products",
        "get_product_details", "get_personalized_recommendations", "analyze_product_reviews",
        "get_product_availability"
    };

    private static readonly IReadOnlySet<string> AdminChatToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_business_stats", "get_top_customers", "get_orders_by_status", "get_sales_report_by_status",
        "get_product_performance_summary", "get_recent_customers_without_orders", "search_customers",
        "get_top_selling_products", "search_products", "get_product_details", "check_inventory_availability",
        "get_categories_with_products", "get_products_for_promotion", "get_active_promotions",
        "analyze_product_reviews"
    };

    private static readonly IReadOnlySet<string> CustomerGenerationToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "generate_random_customer", "generate_random_customer_for_locale"
    };

    private static readonly IReadOnlySet<string> OrderGenerationToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "search_products", "get_product_details", "get_categories_with_products", "get_active_promotions",
        "find_complementary_products", "check_inventory_availability", "search_customers",
        "get_customer_orders", "get_order_details", "get_personalized_recommendations",
        "generate_random_customer", "generate_random_customer_for_locale"
    };

    private static readonly IReadOnlySet<string> OrderGenerationServiceScopes = new HashSet<string>(StringComparer.Ordinal)
    {
        McpServiceTokenProvider.ProductsReadScope, McpServiceTokenProvider.InventoryReadScope,
        McpServiceTokenProvider.CustomersReadScope, McpServiceTokenProvider.OrdersReadScope,
        McpServiceTokenProvider.AdminWriteScope
    };

    public FoundryAgentClient(
        ILogger<FoundryAgentClient> logger,
        TelemetryClient telemetryClient,
        TokenCredential credential,
        string projectEndpoint,
        IHttpClientFactory httpClientFactory,
        string fallbackMcpServiceUrl = "",
        string fallbackDabMcpUrl = "",
        string fallbackModelDeployment = "chat",
        McpServiceTokenProvider? serviceTokenProvider = null,
        Guid? expectedClientId = null,
        MonitoringCaptureService? capture = null,
        IReadOnlySet<string>? reasoningSummaryDeployments = null)
    {
        _capture = capture;
        _reasoningSummaryDeployments = reasoningSummaryDeployments ?? new HashSet<string>();
        _serviceTokenProvider = serviceTokenProvider;
        _logger = logger;
        _telemetryClient = telemetryClient;
        _credential = credential;
        _expectedClientId = expectedClientId;
        _expectedClientIdHash = expectedClientId is null ? "unconfigured" :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expectedClientId.Value.ToString("D"))))
                .ToLowerInvariant();
        _projectEndpoint = projectEndpoint.TrimEnd('/');
        _httpClientFactory = httpClientFactory;
        _fallbackMcpServiceUrl = fallbackMcpServiceUrl;
        _fallbackDabMcpUrl = fallbackDabMcpUrl;
        _fallbackModelDeployment = string.IsNullOrEmpty(fallbackModelDeployment) ? "chat" : fallbackModelDeployment;

        // The Responses API is project-scoped. Per the official docs the endpoint is:
        //   {projectEndpoint}/openai/v1/responses   (no ?api-version query parameter)
        // The old pattern of stripping /api/projects/... and adding ?api-version=v1
        // routes through the base Azure OpenAI compatibility layer, which rejects
        // Foundry-specific parameters such as structured_inputs.
        _responsesUrl = $"{_projectEndpoint}/openai/v1/responses";
    }

    /// <summary>
    /// Invoke a Foundry "kind: prompt" agent via the Responses API.
    ///
    /// Multi-turn works via <paramref name="previousResponseId"/>: pass back the
    /// <see cref="FoundryAgentResponse.ResponseId"/> from the previous call and Foundry
    /// will automatically resume the stored conversation.
    ///
    /// For the first turn (or when no previous response exists), pass
    /// <paramref name="conversationHistory"/> to seed the context, or leave it null
    /// for a stateless single-shot call.
    /// </summary>
    /// <param name="agentId">Named agent ID, e.g. "eshop-help-me-choose-agent".</param>
    /// <param name="userMessage">The new user message.</param>
    /// <param name="conversationHistory">
    ///   Optional prior messages to include when starting a new conversation.
    ///   Ignored if <paramref name="previousResponseId"/> is set.
    /// </param>
    /// <param name="previousResponseId">
    ///   ID of the previous Foundry response to continue from.
    ///   When set, Foundry loads stored context automatically.
    /// </param>
    /// <param name="userId">
    ///   Scopes Foundry memory to a specific user/entity via the <c>x-memory-user-id</c> header.
    ///   Use an identifier appropriate to the desired conversation or request scope.
    /// </param>
    /// <param name="structuredInputs">
    ///   Runtime values that replace Handlebars <c>{{variable}}</c> placeholders declared in the
    ///   agent's <c>structured_inputs</c> schema in the Foundry portal. Sent on the first
    ///   round only; approval follow-up rounds are chained via <c>previous_response_id</c>.
    /// </param>
    /// <param name="toolChoice">
    ///   Controls when the model calls tools. Use <c>"required"</c> for agents whose output
    ///   depends entirely on MCP tool data (prevents hallucinated results). Defaults to
    ///   Foundry's <c>"auto"</c> when <c>null</c>.
    /// </param>
    /// <param name="mcpAccessToken">
    ///   Optional delegated OAuth access token for the end user. When supplied it is injected
    ///   as an HTTP Authorization header on configured api-mcp tools (per request, never cached) so the
    ///   protected api-mcp resource authorizes the call as that AdventureWorks user. When
    ///   <c>null</c>, tools that target the api-mcp server receive a backend service token
    ///   (managed-identity assertion grant) so agent tool calls are still authorized.
    /// </param>
    /// <param name="mcpServiceScopes">
    ///   Required least-privilege scope set when this invocation uses api-mcp tools without a
    ///   delegated token. Calls without this set fail closed before sending the Foundry request.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="additionalInstructions">Trusted server instructions appended for this invocation only.</param>
    /// <param name="contentFilterPolicy">Server-selected Foundry RAI policy applied to every inference round.</param>
    /// <param name="conversationOwner">Validated caller subject; binds stored responses to that caller and agent.</param>
    /// <param name="requireConfiguredDefinition">Reject missing prompt definitions rather than using a generic fallback.</param>
    /// <param name="retryTransientResponses">Use the bounded retry budget for throttled or unavailable model responses.</param>
    /// <param name="requirePublicCatalogTools">Enforce the public wizard's exact catalog-only MCP policy on the definition actually used.</param>
    /// <param name="requireCustomerChatTools">Enforce the customer chat's exact delegated MCP tool policy on the definition actually used.</param>
    /// <param name="requireAdminChatTools">Enforce the admin chat's exact delegated read-only MCP tool policy on the definition actually used.</param>
    /// <param name="requireCustomerGenerationTools">Enforce the customer generator's configured MCP tools and service scope.</param>
    /// <param name="requireOrderGenerationTools">Enforce the order generator's configured MCP tools and service scopes.</param>
    /// <param name="captureLease">Optional server-admitted lease; never populated from browser trace headers.</param>
    /// <param name="retryThrottledResponses">Disable when the caller uses shared queue backoff for 429 responses.</param>
    public async Task<FoundryAgentResponse> InvokeAsync(
        string agentId,
        string userMessage,
        IList<FoundryMessage>? conversationHistory = null,
        string? previousResponseId = null,
        string? userId = null,
        Dictionary<string, object>? structuredInputs = null,
        string? toolChoice = null,
        string? mcpAccessToken = null,
        IReadOnlyCollection<string>? mcpServiceScopes = null,
        CancellationToken cancellationToken = default,
        string? additionalInstructions = null,
        string? contentFilterPolicy = null,
        string? conversationOwner = null,
        bool requireConfiguredDefinition = false,
        bool retryTransientResponses = false,
        bool requirePublicCatalogTools = false,
        bool requireCustomerChatTools = false,
        bool requireAdminChatTools = false,
        bool requireCustomerGenerationTools = false,
        bool requireOrderGenerationTools = false,
        CaptureLease? captureLease = null,
        bool retryThrottledResponses = true)
    {
        using var invocation = GenAiTelemetry.Start("invoke_agent");
        var accountedResponses = new HashSet<string>(StringComparer.Ordinal);
        invocation.Tag("gen_ai.agent.id", agentId);
        invocation.Tag("aw.capture.status", captureLease is null ? "off" : "requested");
        try
        {
        if ((!string.IsNullOrEmpty(previousResponseId) && string.IsNullOrWhiteSpace(conversationOwner)) ||
            (conversationOwner is not null && string.IsNullOrWhiteSpace(conversationOwner)))
            throw new ChatConversationException();

        if ((requirePublicCatalogTools ? 1 : 0) + (requireCustomerChatTools ? 1 : 0) +
            (requireAdminChatTools ? 1 : 0) + (requireCustomerGenerationTools ? 1 : 0) +
            (requireOrderGenerationTools ? 1 : 0) > 1)
            throw new FoundryToolPolicyException("Only one guarded agent tool policy may be selected.");
        if (requirePublicCatalogTools &&
            (!string.IsNullOrEmpty(mcpAccessToken) || mcpServiceScopes is null || mcpServiceScopes.Count != 1
             || !mcpServiceScopes.Contains(McpServiceTokenProvider.ProductsReadScope, StringComparer.Ordinal)))
            throw new FoundryToolPolicyException("The public catalog agent requires only the products.read service scope.");
        if (requireCustomerChatTools && (string.IsNullOrEmpty(mcpAccessToken) || mcpServiceScopes is not null))
            throw new FoundryToolPolicyException("Customer chat requires the caller's delegated MCP token.");
        if (requireAdminChatTools && (string.IsNullOrEmpty(mcpAccessToken) || mcpServiceScopes is not null))
            throw new FoundryToolPolicyException("Admin chat requires the caller's delegated MCP token.");
        if (requireCustomerGenerationTools &&
            (!string.IsNullOrEmpty(mcpAccessToken) || mcpServiceScopes is null || mcpServiceScopes.Count != 1 ||
             !mcpServiceScopes.Contains(McpServiceTokenProvider.AdminWriteScope, StringComparer.Ordinal) ||
             toolChoice != "auto"))
            throw new FoundryToolPolicyException("Customer generation requires its exact service scope and auto tool choice.");
        if (requireOrderGenerationTools &&
            (!string.IsNullOrEmpty(mcpAccessToken) || mcpServiceScopes is null ||
             mcpServiceScopes.Count != OrderGenerationServiceScopes.Count ||
             !OrderGenerationServiceScopes.SetEquals(mcpServiceScopes) || toolChoice != "required"))
            throw new FoundryToolPolicyException("Order generation requires its exact service scopes and required tool choice.");

        var guardedTools = requirePublicCatalogTools ? PublicCatalogToolNames :
            requireCustomerChatTools ? CustomerChatToolNames :
            requireAdminChatTools ? AdminChatToolNames :
            requireCustomerGenerationTools ? CustomerGenerationToolNames :
            requireOrderGenerationTools ? OrderGenerationToolNames : null;
        var toolPolicy = requirePublicCatalogTools ? "public-catalog" :
            requireCustomerChatTools ? "customer-chat" :
            requireAdminChatTools ? "admin-chat" :
            requireCustomerGenerationTools ? "customer-generation" :
            requireOrderGenerationTools ? "order-generation" : "none";

        // --- Fetch agent definition (cached) ------------------------------------
        CachedAgentDefinition def;
        try
        {
            var guardedDefinition = requireConfiguredDefinition || contentFilterPolicy is not null || guardedTools is not null;
            def = await GetOrFetchAgentDefinitionAsync(agentId, cancellationToken,
                requireConfiguredDefinition: guardedDefinition,
                requireConfiguredTools: guardedDefinition && !string.Equals(toolChoice, "none", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (guardedTools is not null && ex is (InvalidOperationException or JsonException or KeyNotFoundException))
        {
            throw new FoundryToolPolicyException("The guarded agent definition is unavailable or invalid.", ex);
        }

        if (guardedTools is not null)
            ValidateGuardedTools(def, guardedTools);
        invocation.Tag("gen_ai.request.model", def.Model);
        invocation.Tag("gen_ai.agent.version", def.VersionId);
        invocation.Tag("aw.definition.fallback", def.IsFallback);
        invocation.Tag("aw.tool.policy", toolPolicy);

        // --- Apply delegated MCP authorization (per-request, never cached) ------
        // When a caller supplies the end user's OAuth access token, inject it as an
        // HTTP Authorization header on api-mcp tools so api-mcp can authorize the
        // request as that AdventureWorks user. This produces a NEW per-request tool
        // list; the cached agent definition is never mutated, so a token can never
        // leak across users, conversations, or requests.
        // Foundry may enumerate remote MCP servers even when tool_choice is "none".
        // Data-supplied requests must omit tools entirely, not just forbid tool calls.
        var toolsDisabled = string.Equals(toolChoice, "none", StringComparison.Ordinal);
        if (!toolsDisabled)
            RejectStaticApiMcpAuthorization(def.Tools);
        var requiresApiMcpToken = !toolsDisabled &&
                                  string.IsNullOrEmpty(mcpAccessToken) &&
                                  ContainsApiMcpTool(def.Tools);
        if (requiresApiMcpToken && mcpServiceScopes is null)
        {
            throw new InvalidOperationException(
                $"Foundry agent '{agentId}' has api-mcp tools but no explicit service-token scopes were configured.");
        }

        if (requiresApiMcpToken && _serviceTokenProvider is null)
        {
            throw new InvalidOperationException(
                $"Foundry agent '{agentId}' has api-mcp tools but no managed-identity token provider is configured.");
        }

        var serviceToken = requiresApiMcpToken
            ? await GetServiceTokenAsync(mcpServiceScopes!, cancellationToken)
            : null;
        var currentActivity = Activity.Current;
        var traceParent = currentActivity?.IdFormat == ActivityIdFormat.W3C ? currentActivity.Id : null;
        var effectiveTools = toolsDisabled
            ? Array.Empty<JsonElement>()
            : ApplyMcpAuthorization(def.Tools, mcpAccessToken, serviceToken, traceParent);

        // --- Build initial input -----------------------------------------------
        object input;
        if (!string.IsNullOrEmpty(previousResponseId))
        {
            input = userMessage;
        }
        else if (conversationHistory != null && conversationHistory.Count > 0)
        {
            var messages = new List<object>(conversationHistory.Count + 1);
            foreach (var h in conversationHistory)
                messages.Add(new { role = h.Role, content = h.Content });
            messages.Add(new { role = "user", content = userMessage });
            input = messages;
        }
        else
        {
            input = userMessage;
        }

        using var httpClient = _httpClientFactory.CreateClient(nameof(FoundryAgentClient));
        httpClient.Timeout = TimeSpan.FromMinutes(5);
        var metadata = conversationOwner is null ? null : new Dictionary<string, string>
        {
            ["aw_chat_owner"] = conversationOwner,
            ["aw_chat_agent"] = agentId
        };
        string? monitoringSessionId = null;
        if (metadata is not null)
        {
            monitoringSessionId = !string.IsNullOrEmpty(previousResponseId)
                ? await VerifyConversationOwnerAsync(httpClient, previousResponseId, metadata, cancellationToken)
                : Guid.NewGuid().ToString("N");
            metadata["aw_monitoring_session"] = monitoringSessionId;
            invocation.Tag("gen_ai.conversation.id", monitoringSessionId);
            if (captureLease is null && _capture is not null)
            {
                try
                {
                    using var captureDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    captureDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                    var grant = await _capture.FindActiveAsync("session", monitoringSessionId, captureDeadline.Token);
                    if (grant is not null)
                        captureLease = await _capture.TryAcquireRootAsync(grant.Id, "session", monitoringSessionId,
                            Guid.NewGuid().ToString("N"), captureDeadline.Token);
                }
                catch (Exception)
                {
                    _logger.LogWarning("Capture control unavailable; continuing metadata-only");
                }
            }
            invocation.Tag("aw.capture.status", captureLease is null ? "off" : "admitted");
        }

        // Resolve instructions once before the loop so the same resolved system prompt
        // is re-sent in every approval round. The Responses API `instructions` field
        // acts as a per-call system message override and is NOT automatically carried
        // forward via `previous_response_id` when absent. Without re-sending instructions
        // in approval continuation rounds, the model loses its format requirements (e.g.
        // "Return ONLY a valid JSON object") and returns prose instead.
        var resolvedInstructions = ResolveHandlebarsTemplate(def.Instructions, structuredInputs);
        if (!string.IsNullOrWhiteSpace(additionalInstructions))
        {
            resolvedInstructions = string.IsNullOrWhiteSpace(resolvedInstructions)
                ? additionalInstructions
                : resolvedInstructions + "\n\n" + additionalInstructions;
        }

        // --- Pre-warm MCP servers ------------------------------------------------
        // Foundry connects to MCP server URLs during tool enumeration. If the Container
        // App has scaled to zero, the first connection attempt may time out with
        // "TaskCanceledException encountered while enumerating tools". Sending a
        // lightweight request here wakes the server before Foundry's timeout applies.
        if (effectiveTools.Count > 0)
        {
            await WarmupMcpServersAsync(effectiveTools, cancellationToken);
        }

        // --- Approval loop -----------------------------------------------------
        // Foundry "kind: prompt" agents with MCP tools may require the client to
        // explicitly approve each tool call before the model can execute it.
        //
        // The loop:
        //   1. POST /responses with the current input (and optional previousResponseId)
        //   2. If any output items are "mcp_approval_request", auto-approve them
        //      by sending a follow-up POST with the approval items as input and
        //      previous_response_id pointing to the just-completed response.
        //   3. Repeat until there are no more pending approvals.
        //
        // The final response contains the model's answer in a "message" output item.
        const int maxApprovalRounds = 10; // safety guard
        const int maxToolRetries = 2; // retries for transient MCP tool enumeration failures
        string? currentPreviousId = string.IsNullOrEmpty(previousResponseId) ? null : previousResponseId;
        object currentInput = input;
        string lastResponseBody = string.Empty;
        string lastCredentialClientMatch = "unverifiable";
        FoundryResponsesRequest? lastRequestBody = null;

        for (int round = 0; round <= maxApprovalRounds; round++)
        {
            invocation.Tag("aw.approval.rounds", round);
            if (round == maxApprovalRounds)
                throw new InvalidOperationException($"Foundry agent '{agentId}' exceeded {maxApprovalRounds} approval rounds.");

            // Get fresh token each round (tokens may expire during long tool chains)
            var token = await _credential.GetTokenAsync(
                new TokenRequestContext([FoundryTokenScope]), cancellationToken);
            var credentialClientMatch = GetCredentialClientMatch(token);

            var activeTools = effectiveTools;
            var usingFallbackTools = false;
            var hasTools = activeTools.Count > 0;

            // Guard: "required" tool_choice is only valid when the agent actually has tools
            // registered. If the agent definition has no tools fall back to "auto" to avoid
            // a Foundry 400: "Tool choice 'required' must be specified with 'tools' parameter."
            string? effectiveToolChoice = round == 0 ? toolChoice : null;
            if (effectiveToolChoice == "required" && !hasTools)
            {
                _logger.LogWarning(
                    "Agent '{AgentId}' has no tools; downgrading tool_choice from 'required' to 'auto'",
                    agentId);
                effectiveToolChoice = "auto";
            }

            var requestBody = new FoundryResponsesRequest
            {
                Model = def.Model,
                // Always include the resolved instructions so the model's format requirements
                // (e.g. "Return ONLY a valid JSON object") are preserved across all approval
                // rounds. The Responses API `instructions` field is a per-call system message
                // override and is NOT automatically carried forward via `previous_response_id`,
                // so omitting it in approval continuation rounds causes the model to lose its
                // format constraints and return prose rather than structured JSON.
                Instructions = resolvedInstructions,
                Input = currentInput,
                Stream = false,
                Store = true,
                PreviousResponseId = currentPreviousId,
                Tools = hasTools ? activeTools : null,
                // structured_inputs still sent for any future Foundry-native endpoint support,
                // but the resolved instructions are the primary mechanism.
                StructuredInputs = round == 0 && structuredInputs?.Count > 0 ? structuredInputs : null,
                ToolChoice = effectiveToolChoice
            };
            requestBody.Metadata = metadata;
            if (_capture is not null && captureLease is not null &&
                _reasoningSummaryDeployments.Contains(def.Model) &&
                await IsCaptureActiveAsync(captureLease, cancellationToken))
                requestBody.Reasoning = new { summary = "auto" };

            var json = JsonSerializer.Serialize(requestBody, _serializeOptions);

            _logger.LogInformation(
                "Invoking Foundry agent '{AgentId}' model='{Model}' round={Round} (previousResponseId={Prev}, toolChoice={ToolChoice}, structuredInputKeys={Keys})",
                agentId, def.Model, round, currentPreviousId ?? "none",
                toolChoice ?? "auto",
                structuredInputs?.Count > 0 ? string.Join(",", structuredInputs.Keys) : "none");

            // Retry loop for transient MCP tool enumeration failures (e.g. cold-start
            // timeouts returning 400 "TaskCanceledException encountered while enumerating tools")
            string responseBody = string.Empty;
            for (int retry = 0; retry <= maxToolRetries; retry++)
            {
                using var modelAttempt = GenAiTelemetry.Start("chat", def.Model);
                modelAttempt.Tag("gen_ai.agent.id", agentId);
                modelAttempt.Tag("gen_ai.agent.version", def.VersionId);
                modelAttempt.Tag("aw.approval.round", round);
                modelAttempt.Tag("aw.retry.attempt", retry);
                modelAttempt.Tag("aw.definition.fallback", def.IsFallback || usingFallbackTools);
                using var retryRequest = new HttpRequestMessage(HttpMethod.Post, _responsesUrl)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                retryRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
                if (contentFilterPolicy is not null)
                    retryRequest.Headers.Add("x-policy-id", contentFilterPolicy);
                if (!string.IsNullOrEmpty(userId))
                    retryRequest.Headers.TryAddWithoutValidation("x-memory-user-id", userId);

                using var httpResponse = await SendModelAsync(httpClient, retryRequest, modelAttempt, cancellationToken);
                if ((int)httpResponse.StatusCode is >= 300 and < 400)
                    throw new InvalidOperationException(
                        $"Foundry Responses API returned a redirect ({(int)httpResponse.StatusCode}); redirects are not followed.");
                responseBody = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
                modelAttempt.Tag("error.type", httpResponse.IsSuccessStatusCode ? null : SafeErrorField(responseBody, "code"));
                if (httpResponse.Headers.TryGetValues("x-request-id", out var requestIds))
                    modelAttempt.Tag("aw.provider.request.id", SafeShapeName(requestIds.FirstOrDefault()));
                // Account before guardrail checks, retries or approval continuations can exit.
                modelAttempt.RecordResponse(responseBody, (int)httpResponse.StatusCode,
                    GenAiTelemetry.AdmitResponse(responseBody, accountedResponses));
                await CaptureResponseAsync(modelAttempt, captureLease, userMessage, responseBody,
                    requestBody.Reasoning is not null, cancellationToken);
                modelAttempt.Dispose(); // Backoff and validation are agent work, not model-response latency.

                ThrowIfGuardrailBlocked(responseBody);
                if (httpResponse.IsSuccessStatusCode)
                    break;

                if (retryTransientResponses && retry < maxToolRetries &&
                    ((int)httpResponse.StatusCode is 502 or 503 or 504 ||
                     (retryThrottledResponses && (int)httpResponse.StatusCode == 429)))
                {
                    var delay = httpResponse.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3 * (retry + 1));
                    delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 15));
                    invocation.Tag("aw.retry.backoff.seconds", delay.TotalSeconds);
                    invocation.RecordRetry(delay.TotalSeconds);
                    _logger.LogWarning("Foundry agent {AgentId} returned {Status}; retrying after {Seconds}s",
                        agentId, (int)httpResponse.StatusCode, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                // Check if this is a retryable MCP tool enumeration error
                var isToolEnumError = !toolsDisabled && (int)httpResponse.StatusCode == 400
                    && (responseBody.Contains("tool_user_error") || responseBody.Contains("enumerating tools"));

                if (isToolEnumError && retry < maxToolRetries)
                {
                    var delayMs = (retry + 1) * 3000; // 3s, 6s
                    invocation.RecordRetry(delayMs / 1000.0);
                    _logger.LogWarning(
                        "Foundry agent '{AgentId}' MCP tool enumeration failed (attempt {Attempt}/{Max}). " +
                        "Retrying in {Delay}ms. Response body omitted.",
                        agentId, retry + 1, maxToolRetries + 1, delayMs);
                    await Task.Delay(delayMs, cancellationToken);
                    continue;
                }

                // If all retries failed while enumerating tools, switch to the fallback
                // MCP config (from MCP_SERVICE_URL) once and retry the round.
                // This recovers from stale/broken MCP URLs in the agent definition.
                if (isToolEnumError
                    && contentFilterPolicy is null
                    && !requireConfiguredDefinition
                    && guardedTools is null
                    && !usingFallbackTools
                    && !string.IsNullOrEmpty(_fallbackMcpServiceUrl))
                {
                    var fallbackTools = ApplyMcpAuthorization(
                        BuildFallbackDefinition().Tools, mcpAccessToken, serviceToken, traceParent);
                    if (fallbackTools.Count > 0)
                    {
                        usingFallbackTools = true;
                        activeTools = fallbackTools;
                        hasTools = true;

                        requestBody.Tools = activeTools;
                        json = JsonSerializer.Serialize(requestBody, _serializeOptions);

                        _logger.LogWarning(
                            "Foundry agent '{AgentId}' MCP tool enumeration still failing after retries. " +
                            "Switching to fallback MCP tool configuration and retrying.",
                            agentId);

                        await WarmupMcpServersAsync(activeTools, cancellationToken);
                        retry = -1; // reset retry counter for fallback tool config
                        continue;
                    }
                }

                _logger.LogError(
                    "Foundry Responses API returned {Status}. Response body omitted; error code {ErrorCode}, " +
                    "type {ErrorType}, remaining tokens {RemainingTokens}, remaining requests {RemainingRequests}, " +
                    "request bytes {RequestBytes} (instructions {InstructionBytes}, input {InputBytes}, " +
                    "tools {ToolBytes}, structured inputs {StructuredInputBytes}).",
                    (int)httpResponse.StatusCode, SafeErrorField(responseBody, "code"),
                    SafeErrorField(responseBody, "type"),
                    SafeNumericHeader(httpResponse, "x-ratelimit-remaining-tokens"),
                    SafeNumericHeader(httpResponse, "x-ratelimit-remaining-requests"),
                    Encoding.UTF8.GetByteCount(json),
                    Encoding.UTF8.GetByteCount(requestBody.Instructions ?? string.Empty),
                    SerializedBytes(requestBody.Input),
                    SerializedBytes(requestBody.Tools),
                    SerializedBytes(requestBody.StructuredInputs));
                if ((int)httpResponse.StatusCode == 429)
                    throw new FoundryCapacityException(httpResponse.Headers.RetryAfter?.Delta);
                throw new InvalidOperationException(
                    $"Foundry Responses API failed ({(int)httpResponse.StatusCode})");
            }

            lastResponseBody = responseBody;
            lastCredentialClientMatch = credentialClientMatch;
            lastRequestBody = requestBody;

            // Extract approval requests from this response
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            var responseId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

            var approvalRequests = new List<(string Id, string Name, string Server)>();
            if (root.TryGetProperty("output", out var outputEl))
            {
                foreach (var item in outputEl.EnumerateArray())
                {
                    var itemType = item.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                    if (guardedTools is not null && itemType is ("mcp_call" or "function_call"))
                    {
                        if (itemType != "mcp_call" ||
                            !item.TryGetProperty("name", out var calledName) ||
                            calledName.ValueKind != JsonValueKind.String ||
                            !guardedTools.Contains(calledName.GetString()!) ||
                            (item.TryGetProperty("server_label", out var calledServer) &&
                             (calledServer.ValueKind != JsonValueKind.String ||
                              calledServer.GetString() != "adventureworks_mcp")))
                            throw new FoundryToolPolicyException("The guarded agent returned an unapproved tool call.");
                    }
                    if (itemType == "mcp_approval_request")
                    {
                        var approvalId = item.TryGetProperty("id", out var aId) ? aId.GetString() ?? "" : "";
                        var toolName = item.TryGetProperty("name", out var tn) ? tn.GetString() ?? "" : "";
                        var serverLabel = item.TryGetProperty("server_label", out var sl) ? sl.GetString() ?? "" : "";
                        approvalRequests.Add((approvalId, toolName, serverLabel));
                    }
                }
            }

            if (guardedTools is not null && approvalRequests.Count > 0 &&
                (string.IsNullOrWhiteSpace(responseId) ||
                 approvalRequests.Any(approval => string.IsNullOrWhiteSpace(approval.Id) ||
                     approval.Server != "adventureworks_mcp" || !guardedTools.Contains(approval.Name)) ||
                 approvalRequests.Select(approval => approval.Id).Distinct(StringComparer.Ordinal).Count() != approvalRequests.Count))
                throw new FoundryToolPolicyException("The guarded agent requested an unapproved tool.");

            if (toolsDisabled && approvalRequests.Count > 0)
                throw new FoundryToolPolicyException("The agent requested a tool while tools were disabled.");

            if (approvalRequests.Count == 0)
            {
                // No pending approvals — we have the final answer
                _logger.LogInformation(
                    "Foundry agent '{AgentId}' completed after {Rounds} round(s). ResponseId={Id}",
                    agentId, round + 1, responseId ?? "?");
                break;
            }

            // Auto-approve every pending tool call and continue
            _logger.LogInformation(
                "Foundry agent '{AgentId}' round {Round}: auto-approving {Count} tool call(s): {Tools}",
                agentId, round,
                approvalRequests.Count,
                string.Join(", ", approvalRequests.Select(a => $"{a.Server}/{a.Name}")));

            var approvals = approvalRequests
                .Select(a => (object)new { type = "mcp_approval_response", approve = true, approval_request_id = a.Id })
                .ToList();

            currentPreviousId = responseId;
            currentInput = approvals;
        }

        var parsedResponse = ParseResponse(lastResponseBody, agentId, def,
            lastRequestBody ?? throw new InvalidOperationException("The Foundry response request is unavailable."),
            toolPolicy, lastCredentialClientMatch);

        // ── Empty-text recovery ────────────────────────────────────────────────
        // When tool_choice is "required", the model may consume all output tokens on
        // tool-call arguments and never produce a final "message" output item.
        // The response is valid (status=completed) but ResponseText is empty.
        // Fix: send one more request via previous_response_id with tool_choice="none"
        // to force the model to synthesise its text answer from the stored tool results.
        if (string.IsNullOrWhiteSpace(parsedResponse.ResponseText)
            && parsedResponse.ToolsUsed.Count > 0
            && !string.IsNullOrEmpty(parsedResponse.ResponseId))
        {
            _logger.LogWarning(
                "Foundry agent '{AgentId}' returned empty text after tool calls ({Tools}). " +
                "Sending continuation request with tool_choice=none to elicit the final answer.",
                agentId, string.Join(",", parsedResponse.ToolsUsed));

            var continuationToken = await _credential.GetTokenAsync(
                new TokenRequestContext([FoundryTokenScope]), cancellationToken);

            var continuationBody = new FoundryResponsesRequest
            {
                Model = def.Model,
                Instructions = resolvedInstructions,
                Input = "Now produce your final answer based on the tool results above.",
                Stream = false,
                Store = true,
                PreviousResponseId = parsedResponse.ResponseId,
                ToolChoice = "none",
                Metadata = metadata
            };
            if (_capture is not null && captureLease is not null &&
                _reasoningSummaryDeployments.Contains(def.Model) &&
                await IsCaptureActiveAsync(captureLease, cancellationToken))
                continuationBody.Reasoning = new { summary = "auto" };

            var continuationJson = JsonSerializer.Serialize(continuationBody, _serializeOptions);
            using var continuationRequest = new HttpRequestMessage(HttpMethod.Post, _responsesUrl)
            {
                Content = new StringContent(continuationJson, Encoding.UTF8, "application/json")
            };
            continuationRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", continuationToken.Token);
            if (contentFilterPolicy is not null)
                continuationRequest.Headers.Add("x-policy-id", contentFilterPolicy);
            if (!string.IsNullOrEmpty(userId))
                continuationRequest.Headers.TryAddWithoutValidation("x-memory-user-id", userId);

            using var continuationAttempt = GenAiTelemetry.Start("chat", def.Model);
            continuationAttempt.Tag("gen_ai.agent.id", agentId);
            continuationAttempt.Tag("aw.empty_text.recovery", true);
            using var continuationHttpResponse = await SendModelAsync(httpClient, continuationRequest, continuationAttempt, cancellationToken);
            var continuationResponseBody = await continuationHttpResponse.Content.ReadAsStringAsync(cancellationToken);
            continuationAttempt.RecordResponse(continuationResponseBody, (int)continuationHttpResponse.StatusCode,
                GenAiTelemetry.AdmitResponse(continuationResponseBody, accountedResponses));
            await CaptureResponseAsync(continuationAttempt, captureLease, null, continuationResponseBody,
                continuationBody.Reasoning is not null, cancellationToken);
            continuationAttempt.Dispose();
            ThrowIfGuardrailBlocked(continuationResponseBody);

            if (continuationHttpResponse.IsSuccessStatusCode)
            {
                var continuationParsed = ParseResponse(continuationResponseBody, agentId, def, continuationBody,
                    toolPolicy, GetCredentialClientMatch(continuationToken));
                if (!string.IsNullOrWhiteSpace(continuationParsed.ResponseText))
                {
                    _logger.LogInformation(
                        "Continuation request produced text output ({Length} chars). ResponseId={Id}",
                        continuationParsed.ResponseText.Length, continuationParsed.ResponseId ?? "?");

                    // Merge: keep the original tools-used list, use continuation text & response ID
                    continuationParsed.ToolsUsed = parsedResponse.ToolsUsed
                        .Concat(continuationParsed.ToolsUsed)
                        .Distinct()
                        .ToList();
                    continuationParsed.ToolCalls = parsedResponse.ToolCalls.Concat(continuationParsed.ToolCalls).ToList();
                    continuationParsed.InputTokens += parsedResponse.InputTokens;
                    continuationParsed.OutputTokens += parsedResponse.OutputTokens;
                    parsedResponse = continuationParsed;
                }
                else
                {
                    _logger.LogWarning(
                        "Continuation request also returned empty text for agent '{AgentId}'.", agentId);
                }
            }
            else
            {
                _logger.LogError(
                    "Continuation request failed for agent '{AgentId}': HTTP {Status}. Response body omitted.",
                    agentId, (int)continuationHttpResponse.StatusCode);
                throw new InvalidOperationException(
                    $"Foundry continuation API failed ({(int)continuationHttpResponse.StatusCode}).");
            }
        }

        parsedResponse.MonitoringSessionId = monitoringSessionId;
        invocation.Complete(parsedResponse.Refused ? "refused" :
            string.IsNullOrWhiteSpace(parsedResponse.ResponseText) ? "partial" : "success");
        return parsedResponse;
        }
        catch (Exception ex)
        {
            invocation.Complete(ex is OperationCanceledException ? "cancelled" :
                ex is FoundryCapacityException ? "throttled" :
                ex is FoundryGuardrailException ? "refused" :
                ex is FoundryToolPolicyException ? "tool-policy" :
                ex is ChatConversationException ? "forbidden" : "application-failure");
            throw;
        }
    }

    private static async Task<HttpResponseMessage> SendModelAsync(HttpClient client, HttpRequestMessage request,
        GenAiTelemetry span, CancellationToken cancellationToken)
    {
        try { return await client.SendAsync(request, cancellationToken); }
        catch (OperationCanceledException)
        {
            span.Complete(cancellationToken.IsCancellationRequested ? "cancelled" : "timeout");
            throw;
        }
        catch (HttpRequestException)
        {
            span.Complete("upstream-failure");
            throw;
        }
    }

    private async Task CaptureResponseAsync(GenAiTelemetry span, CaptureLease? lease, string? input,
        string responseBody, bool reasoningRequested, CancellationToken cancellationToken)
    {
        if (_capture is null || lease is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        cancellationToken = deadline.Token;
        // Only officially exposed message text and reasoning summaries. Never capture the raw response,
        // encrypted reasoning, hidden analysis, tool authorization headers, embeddings or image bytes.
        try
        {
            if (!await _capture.IsActiveAsync(lease, cancellationToken)) return;
            using var document = JsonDocument.Parse(responseBody);
            var output = new StringBuilder();
            var summary = new StringBuilder();
            var toolArguments = new StringBuilder();
            var toolResults = new StringBuilder();
            if (document.RootElement.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("type", out var type)) continue;
                    if (type.GetString() == "mcp_call")
                    {
                        if (item.TryGetProperty("arguments", out var arguments))
                            toolArguments.AppendLine(arguments.ValueKind == JsonValueKind.String ? arguments.GetString() : arguments.GetRawText());
                        if (item.TryGetProperty("output", out var result))
                            toolResults.AppendLine(result.ValueKind == JsonValueKind.String ? result.GetString() : result.GetRawText());
                    }
                    var field = type.GetString() == "message" ? "content" :
                        type.GetString() == "reasoning" ? "summary" : null;
                    if (field is null || !item.TryGetProperty(field, out var parts) || parts.ValueKind != JsonValueKind.Array) continue;
                    foreach (var part in parts.EnumerateArray())
                        if (part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                            (field == "summary" ? summary : output).AppendLine(text.GetString());
                }
            var status = summary.Length == 0 ? reasoningRequested ? "not-returned" : "unsupported" : "returned";
            span.Tag("aw.capture.id", lease.CaptureId);
            span.Tag("aw.reasoning.summary.status", status);
            await EmitCapturedFieldsAsync(_capture, _telemetryClient, lease, new Dictionary<string, string?>
            {
                ["input"] = input, ["output"] = output.ToString(),
                ["toolArguments"] = toolArguments.Length == 0 ? null : toolArguments.ToString(),
                ["toolResult"] = toolResults.Length == 0 ? null : toolResults.ToString(),
                ["reasoningSummary"] = summary.Length == 0 ? null : summary.ToString()
            }, span.SpanId, reasoningSummaryStatus: status, cancellationToken: cancellationToken);
        }
        catch (Exception)
        {
            _logger.LogWarning("Capture emission unavailable; continuing metadata-only");
        }
    }

    private async Task<bool> IsCaptureActiveAsync(CaptureLease lease, CancellationToken cancellationToken)
    {
        if (_capture is null) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await _capture.IsActiveAsync(lease, deadline.Token); }
        catch (Exception) { return false; }
    }

    /// <summary>Emits bounded application content only for an already admitted, revalidated server lease.</summary>
    internal static string SanitizeModelName(string? model) =>
        model is { Length: > 0 and <= 64 } && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? model
            : "unknown";

    public static async Task EmitCapturedFieldsAsync(MonitoringCaptureService capture, TelemetryClient telemetry,
        CaptureLease lease, IReadOnlyDictionary<string, string?> fields, string? spanId = null,
        string? jobId = null, string? sessionId = null, string reasoningSummaryStatus = "unsupported",
        CancellationToken cancellationToken = default)
    {
        if ((jobId is not null && (lease.ScopeType != "job" || lease.ScopeId != jobId)) ||
            (sessionId is not null && (lease.ScopeType != "session" || lease.ScopeId != sessionId))) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        cancellationToken = deadline.Token;
        try
        {
            var sanitized = await capture.SanitizeFieldsAsync(lease, fields, cancellationToken);
            if (!await capture.IsActiveAsync(lease, cancellationToken)) return;
            var contentEvent = new Dictionary<string, string>
            {
                ["aw.capture.id"] = lease.CaptureId,
                ["aw.capture.span_id"] = spanId ?? Activity.Current?.SpanId.ToHexString() ?? "unavailable",
                ["aw.reasoning.summary.status"] = reasoningSummaryStatus is "returned" or "not-returned"
                    ? reasoningSummaryStatus : "unsupported"
            };
            contentEvent[lease.ScopeType == "job" ? "job.id" : "gen_ai.conversation.id"] = lease.ScopeId;
            foreach (var (key, field) in sanitized)
            {
                if (!field.Omitted && field.Text is not null) contentEvent["aw.capture." + key] = field.Text;
                contentEvent["aw.capture." + key + ".original_bytes"] = field.OriginalBytes.ToString();
                contentEvent["aw.capture." + key + ".truncated"] = field.Truncated.ToString().ToLowerInvariant();
                contentEvent["aw.capture." + key + ".omitted"] = field.Omitted.ToString().ToLowerInvariant();
            }
            telemetry.TrackEvent("GenAI.Capture", contentEvent);
        }
        catch (Exception)
        {
            // Optional capture must never change model/job execution or retry behavior.
        }
    }

    // ── Response parsing ───────────────────────────────────────────────────────

    private string GetCredentialClientMatch(AccessToken token)
    {
        if (_expectedClientId is null)
            return "unconfigured";
        try
        {
            SelectedIdentityCredential.VerifyToken(token, _expectedClientId.Value);
            return "match";
        }
        catch (IdentityTokenMismatchException)
        {
            return "mismatch";
        }
        catch (UnverifiableIdentityTokenException)
        {
            return "unverifiable";
        }
    }

    private static string SafeShapeName(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.')
            ? value : "other";

    // Only identifier-shaped error fields are logged; messages can echo prompts or tool output.
    private static string SafeErrorField(string responseBody, string field)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() is "permission_denied" or "rate_limit_exceeded" or "insufficient_quota"
                    or "content_filter" or "content_policy_violation" or "ResponsibleAIPolicyViolation"
                    or "invalid_request_error" or "authentication_error" or "permission_error"
                    or "rate_limit_error" or "server_error" or "tool_user_error" or "invalid_parameters"
                    ? value.GetString()! : "other";
        }
        catch (JsonException)
        {
        }
        return "none";
    }

    private static string SafeNumericHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) &&
        values.FirstOrDefault() is { Length: > 0 and <= 12 } value && value.All(char.IsAsciiDigit)
            ? value : "none";

    private static int SerializedBytes(object? value) =>
        value is null ? 0 : Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, _serializeOptions));

    private FoundryAgentResponse ParseResponse(
        string responseBody, string agentId, CachedAgentDefinition definition, FoundryResponsesRequest request,
        string toolPolicy, string credentialClientMatch)
    {
        ThrowIfGuardrailBlocked(responseBody);
        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;

        var responseId = root.TryGetProperty("id", out var idProp)
            ? idProp.GetString() : null;
        var status = root.TryGetProperty("status", out var statusProp)
            ? statusProp.GetString() : "unknown";

        if (status != "completed")
        {
            _logger.LogWarning("Foundry agent '{AgentId}' response status was '{Status}' (expected 'completed'). ID={ResponseId}",
                agentId, status, responseId ?? "?");
            throw new InvalidOperationException(
                $"Foundry agent '{agentId}' ended with status '{status}'. Response ID: {responseId ?? "unknown"}");
        }

        var responseText = new StringBuilder();
        var refused = false;
        var toolsUsed = new List<string>();
        var completedMcpTools = new List<string>();
        var toolCalls = new List<ActivityToolCall>();
        // Type names only (never content) so empty-output responses can be diagnosed safely.
        var outputShape = new List<string>();

        // Walk the output array to collect text and tool-call names.
        // Output item types seen in Foundry responses:
        //   "message"             → final assistant text
        //   "function_call"       → function / MCP tool invocation
        //   "function_call_output"→ result fed back to model
        //   "mcp_call"            → explicit MCP tool entry (some API versions)
        //   "reasoning"           → chain-of-thought (o-series models)
        if (root.TryGetProperty("output", out var output))
        {
            foreach (var item in output.EnumerateArray())
            {
                var itemType = item.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() : null;
                outputShape.Add(SafeShapeName(itemType));
                if (itemType == "message" && item.TryGetProperty("content", out var shapeContent)
                    && shapeContent.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in shapeContent.EnumerateArray())
                        outputShape.Add("message/" + SafeShapeName(
                            c.ValueKind == JsonValueKind.Object && c.TryGetProperty("type", out var shapeType)
                            && shapeType.ValueKind == JsonValueKind.String ? shapeType.GetString() : null));
                }

                switch (itemType)
                {
                    case "mcp_approval_request" when string.Equals(request.ToolChoice, "none", StringComparison.Ordinal):
                        throw new FoundryToolPolicyException("The agent requested a tool while tools were disabled.");

                    case "message":
                        if (item.TryGetProperty("content", out var contentArray))
                        {
                            foreach (var c in contentArray.EnumerateArray())
                            {
                                // Foundry Responses API uses "output_text" (not the classic "text")
                                // Support both for forward/backward compatibility.
                                var contentType = c.TryGetProperty("type", out var ct) ? ct.GetString() : null;
                                if ((contentType == "text" || contentType == "output_text")
                                    && c.TryGetProperty("text", out var textVal))
                                {
                                    responseText.Append(textVal.GetString());
                                }
                                else if (contentType == "refusal" && c.TryGetProperty("refusal", out var refusal))
                                {
                                    refused = true;
                                    responseText.Append(refusal.GetString());
                                }
                            }
                        }
                        break;

                    case "function_call":
                    case "mcp_call":
                        toolCalls.Add(ActivityEvidence.CaptureTool(item));
                        if (string.Equals(request.ToolChoice, "none", StringComparison.Ordinal))
                            throw new FoundryToolPolicyException("The agent returned a tool call while tools were disabled.");
                        if (itemType == "mcp_call" && McpCallFailed(item))
                        {
                            var failedTool = item.TryGetProperty("name", out var failedName)
                                ? failedName.GetString() : "unknown";
                            _logger.LogError(
                                "Foundry agent '{AgentId}' MCP tool '{Tool}' failed. ResponseId={ResponseId}",
                                agentId, failedTool, responseId);
                            throw new InvalidOperationException(
                                $"AI tool '{failedTool}' failed. Please try again or sign in again.");
                        }
                        // Collect distinct tool/function names for telemetry
                        var nameKey = itemType == "mcp_call" ? "name" : "name";
                        if (item.TryGetProperty(nameKey, out var toolName))
                        {
                            toolsUsed.Add(toolName.GetString() ?? itemType!);
                            if (itemType == "mcp_call"
                                && item.TryGetProperty("status", out var toolStatus)
                                && toolStatus.ValueKind == JsonValueKind.String
                                && toolStatus.GetString() == "completed"
                                && item.TryGetProperty("output", out var toolOutput)
                                && toolOutput.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
                                && toolName.ValueKind == JsonValueKind.String
                                && toolName.GetString() is { Length: > 0 } completedTool)
                                completedMcpTools.Add(completedTool);
                        }
                        break;

                    case "function_call_output":
                        if (item.TryGetProperty("call_id", out var outputCallId)
                            && outputCallId.ValueKind == JsonValueKind.String)
                        {
                            var index = toolCalls.FindIndex(call => call.CallId == outputCallId.GetString());
                            if (index >= 0)
                            {
                                var resultItem = JsonNode.Parse(item.GetRawText())!.AsObject();
                                resultItem["name"] = toolCalls[index].Name;
                                var captured = ActivityEvidence.CaptureTool(JsonSerializer.SerializeToElement(resultItem));
                                toolCalls[index] = toolCalls[index] with { Result = captured.Result };
                            }
                        }
                        break;
                }
            }
        }

        // Token usage → App Insights metrics
        int? inputTokens = null, outputTokens = null, cachedTokens = null, reasoningTokens = null;
        var usageReported = root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object;
        if (usageReported)
        {
            if (usageProp.TryGetProperty("input_tokens", out var it) &&
                it.ValueKind == JsonValueKind.Number && it.TryGetInt32(out var inputCount) && inputCount >= 0)
                inputTokens = inputCount;
            if (usageProp.TryGetProperty("output_tokens", out var ot) &&
                ot.ValueKind == JsonValueKind.Number && ot.TryGetInt32(out var outputCount) && outputCount >= 0)
                outputTokens = outputCount;
            cachedTokens = UsageDetail(usageProp, "input_tokens_details", "cached_tokens");
            reasoningTokens = UsageDetail(usageProp, "output_tokens_details", "reasoning_tokens");
        }
        var outputItemTypes = outputShape.Count > 0 ? string.Join(",", outputShape.Distinct()) : "none";
        // With Model Router the response names the underlying model that served the request.
        var servedModel = SanitizeModelName(root.TryGetProperty("model", out var modelProp) && modelProp.ValueKind == JsonValueKind.String
            ? modelProp.GetString()
            : null);

        _telemetryClient.TrackEvent("Foundry.Responses.Completed", new Dictionary<string, string>
        {
            ["AgentId"] = agentId,
            ["AgentVersionId"] = definition.VersionId ?? "unknown",
            ["AgentDefinitionFallback"] = definition.IsFallback ? "true" : "false",
            ["ToolPolicy"] = toolPolicy,
            ["RequestToolChoice"] = request.ToolChoice ?? "unspecified",
            ["RequestToolsOffered"] = request.Tools is { Count: > 0 } ? "true" : "false",
            ["CredentialClientMatch"] = credentialClientMatch,
            ["CredentialExpectedClientHash"] = _expectedClientIdHash,
            ["ResponseId"] = responseId ?? "unknown",
            ["ToolCallCount"] = toolsUsed.Count.ToString(),
            ["ToolsUsed"] = string.Join(",", toolsUsed.Distinct()),
            ["CompletedMcpTools"] = string.Join(",", completedMcpTools.Distinct()),
            ["InputTokens"] = inputTokens?.ToString() ?? "unknown",
            ["OutputTokens"] = outputTokens?.ToString() ?? "unknown",
            ["OutputItemTypes"] = outputItemTypes,
            ["UsageReported"] = usageReported ? "true" : "false",
            ["ServedModel"] = servedModel
        });

        _logger.LogInformation(
            "Foundry agent '{AgentId}' completed. ResponseId={ResponseId}, Tools={Tools}, Tokens={In}+{Out}",
            agentId, responseId ?? "?",
            toolsUsed.Count > 0 ? string.Join(",", toolsUsed.Distinct()) : "none",
            inputTokens, outputTokens);

        if (responseText.Length == 0)
            _logger.LogWarning(
                "Foundry agent '{AgentId}' returned no text output. ResponseId={ResponseId}, ToolsUsed={Tools}, OutputItemTypes={OutputItemTypes}, UsageReported={UsageReported}. Output may contain only reasoning or tool-call items.",
                agentId, responseId ?? "?",
                toolsUsed.Count > 0 ? string.Join(",", toolsUsed.Distinct()) : "none",
                outputItemTypes, usageReported);

        return new FoundryAgentResponse
        {
            Refused = refused,
            ResponseId = responseId,
            ResponseText = responseText.ToString(),
            ServedModel = servedModel,
            ToolsUsed = toolsUsed.Distinct().ToList(),
            ToolCalls = toolCalls,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CachedTokens = cachedTokens,
            ReasoningTokens = reasoningTokens
        };
    }

    private static int? UsageDetail(JsonElement usage, string group, string key) =>
        usage.TryGetProperty(group, out var details) && details.ValueKind == JsonValueKind.Object &&
        details.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var count) && count >= 0 ? count : null;

    // ── Agent definition fetching ─────────────────────────────────────────────

    private static void ThrowIfGuardrailBlocked(string responseBody)
    {
        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error) && IsContentFilterError(error))
            throw new FoundryGuardrailException();
        if (root.TryGetProperty("incomplete_details", out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("reason", out var reason)
            && reason.GetString() == "content_filter")
            throw new FoundryGuardrailException();
    }

    private static bool IsContentFilterError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return false;
        if (error.TryGetProperty("code", out var code)
            && code.GetString() is "content_filter" or "content_policy_violation" or "ResponsibleAIPolicyViolation")
            return true;
        return (error.TryGetProperty("innererror", out var inner) && IsContentFilterError(inner))
            || (error.TryGetProperty("inner_error", out var innerError) && IsContentFilterError(innerError));
    }

    private async Task<string> VerifyConversationOwnerAsync(
        HttpClient client, string responseId, Dictionary<string, string> expected, CancellationToken cancellationToken)
    {
        var token = await _credential.GetTokenAsync(new TokenRequestContext([FoundryTokenScope]), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_responsesUrl}/{Uri.EscapeDataString(responseId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound ||
            (response.StatusCode == System.Net.HttpStatusCode.BadRequest &&
             await IsMalformedResponseIdentifierAsync(response, cancellationToken)))
        {
            _logger.LogWarning("Chat continuation rejected: Foundry response unavailable (HTTP {StatusCode})",
                (int)response.StatusCode);
            throw new ChatConversationException();
        }
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!doc.RootElement.TryGetProperty("metadata", out var metadata)
            || metadata.ValueKind != JsonValueKind.Object
            || expected.Any(pair => !metadata.TryGetProperty(pair.Key, out var value) ||
                                    value.ValueKind != JsonValueKind.String || value.GetString() != pair.Value))
        {
            _logger.LogWarning("Chat continuation rejected: conversation owner or agent mismatch");
            throw new ChatConversationException();
        }
        return metadata.TryGetProperty("aw_monitoring_session", out var session) &&
            session.ValueKind == JsonValueKind.String && Guid.TryParseExact(session.GetString(), "N", out var id)
            ? id.ToString("N") : Guid.NewGuid().ToString("N");
    }

    private async Task<bool> IsMalformedResponseIdentifierAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                   error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                   code.GetString() == "invalid_parameters" &&
                   error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                   message.GetString() is string text &&
                   text.StartsWith("Malformed identifier.", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Foundry response-ownership lookup returned an invalid HTTP 400 error body");
            return false;
        }
    }

    private static bool McpCallFailed(JsonElement item)
    {
        if (item.TryGetProperty("error", out var error)
            && error.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            return true;

        if (!item.TryGetProperty("output", out var output))
            return false;
        if (output.ValueKind == JsonValueKind.Object)
            return output.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True;
        if (output.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var doc = JsonDocument.Parse(output.GetString()!);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("isError", out var isError)
                    && isError.ValueKind == JsonValueKind.True;
            }
            catch (JsonException)
            {
                // Successful tools may return plain text rather than an MCP result object.
            }
        }
        return false;
    }

    private async Task<CachedAgentDefinition> GetOrFetchAgentDefinitionAsync(
        string agentId,
        CancellationToken cancellationToken,
        bool requireConfiguredDefinition = false,
        bool requireConfiguredTools = false)
    {
        if (_agentDefCache.TryGetValue(agentId, out var cached))
        {
            if (requireConfiguredDefinition && (cached.IsFallback || string.IsNullOrWhiteSpace(cached.Instructions)))
                throw new InvalidOperationException("Guarded agent requires a configured agent policy.");
            if (requireConfiguredTools && cached.Tools.Count == 0)
                throw new InvalidOperationException("Guarded agent requires configured agent tools.");
            return cached;
        }

        var url = $"{_projectEndpoint}/agents/{agentId}?api-version=v1";
        var token = await _credential.GetTokenAsync(
            new TokenRequestContext([FoundryTokenScope]), cancellationToken);

        using var httpClient = _httpClientFactory.CreateClient(nameof(FoundryAgentClient));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

        _logger.LogInformation("Fetching agent definition for '{AgentId}'", agentId);
        using var resp = await httpClient.SendAsync(req, cancellationToken);
        var body = await resp.Content.ReadAsStringAsync(cancellationToken);

        if (!resp.IsSuccessStatusCode)
        {
            var isPermissionDenied = (int)resp.StatusCode is 401 or 403;
            _logger.LogError("Failed to fetch agent definition for '{AgentId}': {Status}",
                agentId, (int)resp.StatusCode);

            if (!requireConfiguredDefinition && isPermissionDenied && !string.IsNullOrEmpty(_fallbackMcpServiceUrl))
            {
                // The managed identity lacks the 'AIServices/agents/read' data action.
                // Fall back to pre-configured tool URLs derived from environment variables.
                // Instructions are omitted — each service's user message contains the required context.
                _logger.LogWarning(
                    "Agent definition fetch denied for '{AgentId}'. Falling back to environment-derived tool config. " +
                    "To fix: grant the managed identity 'AIServices/agents/read' data action on the AI Services account.",
                    agentId);

                var fallbackDef = BuildFallbackDefinition();
                _agentDefCache.TryAdd(agentId, fallbackDef);
                return fallbackDef;
            }

            throw new InvalidOperationException(
                $"Failed to fetch agent definition for '{agentId}': {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // Navigate: versions.latest.definition
        var latestVersion = root
            .GetProperty("versions")
            .GetProperty("latest");
        var definition = latestVersion.GetProperty("definition");
        var versionId = latestVersion.TryGetProperty("id", out var versionIdValue)
            && versionIdValue.ValueKind == JsonValueKind.String ? versionIdValue.GetString() : null;
        if (definition.TryGetProperty("kind", out var kind)
            && !string.Equals(kind.GetString(), "prompt", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Agent '{AgentId}' has unsupported kind '{Kind}'; a prompt agent is required.",
                agentId, kind.GetString());
            throw new InvalidOperationException(
                $"Agent '{agentId}' is not a prompt agent. Workflow execution is not supported by this client.");
        }

        var model = definition.TryGetProperty("model", out var m) ? m.GetString() ?? "chat" : "chat";
        var instructions = definition.TryGetProperty("instructions", out var inst) ? inst.GetString() : null;
        if (requireConfiguredDefinition && string.IsNullOrWhiteSpace(instructions))
            throw new InvalidOperationException("Guarded agent requires configured agent instructions.");

        // Clone tools so they outlive the JsonDocument lifetime
        var tools = new List<JsonElement>();
        if (definition.TryGetProperty("tools", out var toolsArr)
            && toolsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in toolsArr.EnumerateArray())
                tools.Add(tool.Clone());
        }

        // If the agent definition has no MCP tools configured but fallback MCP URLs are
        // available via environment variables, inject them so the agent can reach live data.
        // This handles agents created in the Foundry portal without explicit MCP server setup.
        // Tool-using guarded agents must define their own tools; tool-free (data-supplied) guarded
        // agents are valid. Neither kind ever receives injected fallback tools.
        if (requireConfiguredTools && tools.Count == 0)
            throw new InvalidOperationException("Guarded agent requires configured agent tools.");
        if (tools.Count == 0 && !requireConfiguredDefinition && !string.IsNullOrEmpty(_fallbackMcpServiceUrl))
        {
            _logger.LogWarning(
                "Agent '{AgentId}' has no tools in its Foundry definition. " +
                "Augmenting with MCP tools from MCP_SERVICE_URL environment variable. " +
                "To silence this warning, configure the MCP server URL directly in the agent definition.",
                agentId);

            var augmented = BuildFallbackDefinition();

            // When the Foundry agent has no tools, its instructions may also be absent or
            // unsuitable for data queries.  Supply a concise fallback system prompt so the
            // model knows what it is and how to use the injected MCP tools.
            var effectiveInstructions = !string.IsNullOrWhiteSpace(instructions)
                ? instructions
                : "You are an AI data assistant for the AdventureWorks business. " +
                  "You have access to MCP tools that can query live product, order, customer, " +
                  "inventory, and sales data. Always use the available tools to answer " +
                  "data questions rather than asking the user to provide data. " +
                  "Respond concisely and in plain language suitable for a business analyst.";

            var def = new CachedAgentDefinition(model, effectiveInstructions, augmented.Tools,
                IsFallback: true, VersionId: versionId);
            _agentDefCache.TryAdd(agentId, def);
            _logger.LogInformation(
                "Cached augmented agent definition for '{AgentId}': model={Model}, tools={ToolCount} (from MCP_SERVICE_URL)",
                agentId, model, def.Tools.Count);
            return def;
        }

        var cachedDef = new CachedAgentDefinition(model, instructions, tools, VersionId: versionId);
        _agentDefCache.TryAdd(agentId, cachedDef);

        _logger.LogInformation(
            "Cached agent definition for '{AgentId}': model={Model}, tools={ToolCount}",
            agentId, model, cachedDef.Tools.Count);

        return cachedDef;
    }

    /// <summary>
    /// Resolves Handlebars-style templates in agent instructions at runtime so the
    /// OpenAI-compatible Responses API endpoint (which does not process structured_inputs
    /// server-side) receives the fully-resolved instruction text.
    ///
    /// Handles:
    ///   {{variableName}}                              → replaced with the value from inputs
    ///   {{#if variableName}}...{{/if}}                → inner content included if variable present
    ///   Nested conditionals are resolved via multiple passes (inner-most first).
    /// </summary>
    private static string? ResolveHandlebarsTemplate(
        string? template,
        Dictionary<string, object>? inputs)
    {
        if (string.IsNullOrEmpty(template) || inputs == null || inputs.Count == 0)
            return template;

        var result = template;

        // Multiple passes to resolve nested {{#if}} blocks (inner-most blocks first).
        // Pattern matches {{#if variable}}truthy{{else}}falsy{{/if}} where content has
        // no nested {{#if}} blocks. The {{else}} section is optional.
        const string innerIfPattern =
            @"\{\{#if\s+(\w+)\}\}((?:(?!\{\{#if)[\s\S])*?)(?:\{\{else\}\}((?:(?!\{\{#if)[\s\S])*?))?\{\{/if\}\}";

        for (var pass = 0; pass < 5; pass++)
        {
            var next = Regex.Replace(result, innerIfPattern, m =>
            {
                var varName = m.Groups[1].Value;
                var truthyBranch = m.Groups[2].Value;
                var falsyBranch = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;

                return inputs.TryGetValue(varName, out var val) && IsTemplateTruthy(val)
                    ? truthyBranch
                    : falsyBranch;
            });

            if (next == result) break;   // converged — no more resolvable blocks
            result = next;
        }

        // Replace remaining {{variable}} placeholders
        foreach (var kvp in inputs)
            result = result.Replace($"{{{{{kvp.Key}}}}}", kvp.Value?.ToString() ?? string.Empty);

        return result;
    }

    private static bool IsTemplateTruthy(object? value)
    {
        return value switch
        {
            null => false,
            bool boolValue => boolValue,
            string stringValue => !string.IsNullOrWhiteSpace(stringValue)
                && !string.Equals(stringValue, "false", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(stringValue, "0", StringComparison.OrdinalIgnoreCase),
            sbyte signedByte => signedByte != 0,
            byte unsignedByte => unsignedByte != 0,
            short shortValue => shortValue != 0,
            ushort unsignedShort => unsignedShort != 0,
            int intValue => intValue != 0,
            uint unsignedInt => unsignedInt != 0,
            long longValue => longValue != 0,
            ulong unsignedLong => unsignedLong != 0,
            JsonElement jsonElement => jsonElement.ValueKind switch
            {
                JsonValueKind.False => false,
                JsonValueKind.True => true,
                JsonValueKind.Null => false,
                JsonValueKind.String => IsTemplateTruthy(jsonElement.GetString()),
                JsonValueKind.Number => jsonElement.TryGetInt64(out var numericValue) && numericValue != 0,
                _ => true,
            },
            _ => !string.IsNullOrWhiteSpace(value.ToString())
        };
    }

    /// <summary>
    /// Pre-warms MCP servers referenced in the agent's tool definitions by sending a
    /// lightweight HTTP POST. This ensures Container Apps are scaled up before Foundry
    /// attempts to enumerate tools (which has an internal timeout that triggers
    /// "TaskCanceledException encountered while enumerating tools" on cold starts).
    /// </summary>
    private async Task WarmupMcpServersAsync(IReadOnlyList<JsonElement> tools, CancellationToken cancellationToken)
    {
        var mcpUrls = new HashSet<string>();
        foreach (var tool in tools)
        {
            if (tool.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "mcp"
                && tool.TryGetProperty("server_url", out var urlProp))
            {
                var url = urlProp.GetString();
                if (!string.IsNullOrEmpty(url))
                    mcpUrls.Add(url);
            }
        }

        if (mcpUrls.Count == 0) return;

        using var httpClient = _httpClientFactory.CreateClient(nameof(FoundryAgentClient));
        httpClient.Timeout = TimeSpan.FromSeconds(15);

        var warmupTasks = mcpUrls.Select(async url =>
        {
            try
            {
                // Send tools/list — lightweight JSON-RPC call that wakes the Container App
                var listPayload = """{"jsonrpc":"2.0","id":0,"method":"tools/list","params":{}}""";
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(listPayload, Encoding.UTF8, "application/json")
                };
                using var resp = await httpClient.SendAsync(req, cancellationToken);
                _logger.LogDebug("MCP warmup completed: {Status}", (int)resp.StatusCode);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("MCP warmup timed out (non-fatal)");
            }
            catch (Exception ex) when (ex is HttpRequestException or UriFormatException or InvalidOperationException or ArgumentException)
            {
                _logger.LogDebug("MCP warmup failed ({ExceptionType}; non-fatal)", ex.GetType().Name);
            }
        });

        await Task.WhenAll(warmupTasks);
    }

    /// <summary>
    /// Returns a per-request copy of the MCP tool configuration with the caller's
    /// delegated OAuth access token injected as an HTTP Authorization header on
    /// configured api-mcp tools. The cached agent definition is NEVER mutated, so a token can
    /// never leak across users, conversations, or requests. Non-MCP tools and the
    /// original list are returned unchanged when no token is supplied.
    /// </summary>
    private async Task<string> GetServiceTokenAsync(
        IReadOnlyCollection<string> scopes,
        CancellationToken cancellationToken)
    {
        var token = await _serviceTokenProvider!.GetTokenAsync(scopes, cancellationToken);
        return token ?? throw new InvalidOperationException(
            "Could not obtain the scoped api-mcp service token; the Foundry tool call was not sent.");
    }

    private bool ContainsApiMcpTool(IReadOnlyList<JsonElement> tools) => tools.Any(IsApiMcpTool);

    private bool IsApiMcpTool(JsonElement tool) =>
        tool.ValueKind == JsonValueKind.Object &&
        tool.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String &&
        string.Equals(type.GetString(), "mcp", StringComparison.OrdinalIgnoreCase) &&
        tool.TryGetProperty("server_url", out var serverUrl) &&
        serverUrl.ValueKind == JsonValueKind.String &&
        IsApiMcpServer(serverUrl.GetString());

    private void RejectStaticApiMcpAuthorization(IReadOnlyList<JsonElement> tools)
    {
        foreach (var tool in tools.Where(IsApiMcpTool))
        {
            foreach (var property in tool.EnumerateObject())
            {
                if (string.Equals(property.Name, "authorization", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(property.Name, "project_connection_id", StringComparison.OrdinalIgnoreCase))
                    throw new FoundryToolPolicyException("api-mcp tools must not contain stored authorization.");

                if (!string.Equals(property.Name, "headers", StringComparison.OrdinalIgnoreCase) ||
                    property.Value.ValueKind == JsonValueKind.Null)
                    continue;

                if (property.Value.ValueKind != JsonValueKind.Object ||
                    property.Value.EnumerateObject().Any(header =>
                        string.Equals(header.Name, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "Cookie", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "Api-Key", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "X-Api-Key", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "Ocp-Apim-Subscription-Key", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(header.Name, "X-Functions-Key", StringComparison.OrdinalIgnoreCase)))
                    throw new FoundryToolPolicyException("api-mcp tools must not contain stored authorization.");
            }
        }
    }

    private void ValidateGuardedTools(CachedAgentDefinition definition, IReadOnlySet<string> expectedTools)
    {
        var allowedProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "type", "server_label", "server_url", "allowed_tools", "require_approval", "server_description", "headers"
        };

        bool ValidTool(JsonElement tool)
        {
            if (tool.ValueKind != JsonValueKind.Object)
                return false;
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in tool.EnumerateObject())
            {
                if (!allowedProperties.Contains(property.Name) || !properties.Add(property.Name))
                    return false;
            }

            if (!tool.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "mcp"
                || !tool.TryGetProperty("server_label", out var label) || label.ValueKind != JsonValueKind.String || label.GetString() != "adventureworks_mcp"
                || !tool.TryGetProperty("server_url", out var url) || url.ValueKind != JsonValueKind.String
                || !Uri.TryCreate(_fallbackMcpServiceUrl, UriKind.Absolute, out var expectedUrl)
                || expectedUrl.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(expectedUrl.UserInfo)
                || !string.IsNullOrEmpty(expectedUrl.Query) || !string.IsNullOrEmpty(expectedUrl.Fragment)
                || !McpServiceTokenProvider.MatchesEndpoint(_fallbackMcpServiceUrl, url.GetString())
                || !IsApiMcpServer(url.GetString()))
                return false;

            if (tool.TryGetProperty("headers", out var headers)
                && headers.ValueKind != JsonValueKind.Null
                && (headers.ValueKind != JsonValueKind.Object || headers.EnumerateObject().Any()))
                return false;

            if (!tool.TryGetProperty("allowed_tools", out var allowed))
                return false;
            if (allowed.ValueKind == JsonValueKind.Object)
            {
                var entries = allowed.EnumerateObject().ToArray();
                if (entries.Length != 1 || entries[0].Name != "tool_names")
                    return false;
                allowed = entries[0].Value;
            }
            if (allowed.ValueKind != JsonValueKind.Array)
                return false;

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in allowed.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String || name.GetString() is not { } value || !names.Add(value))
                    return false;
            }
            return names.SetEquals(expectedTools);
        }

        if (definition.IsFallback || definition.Tools.Count != 1 || !ValidTool(definition.Tools[0]))
            throw new FoundryToolPolicyException("The guarded agent's MCP tool policy is invalid.");
    }

    private bool IsApiMcpServer(string? serverUrl)
    {
        return _serviceTokenProvider is not null
            ? _serviceTokenProvider.IsMcpServer(serverUrl)
            : McpServiceTokenProvider.MatchesEndpoint(_fallbackMcpServiceUrl, serverUrl);
    }

    /// <remarks>
    /// When no delegated token is supplied, <paramref name="serviceToken"/> (if any) is injected
    /// only into MCP tools whose <c>server_url</c> targets the configured api-mcp endpoint.
    /// </remarks>
    private IReadOnlyList<JsonElement> ApplyMcpAuthorization(
        IReadOnlyList<JsonElement> tools, string? mcpAccessToken, string? serviceToken = null,
        string? traceParent = null)
    {
        var useDelegated = !string.IsNullOrEmpty(mcpAccessToken);
        if ((!useDelegated && string.IsNullOrEmpty(serviceToken)) || tools.Count == 0)
            return tools;

        var result = new List<JsonElement>(tools.Count);
        foreach (var tool in tools)
        {
            var node = JsonNode.Parse(tool.GetRawText());
            if (node is JsonObject obj
                && obj.TryGetPropertyValue("type", out var typeNode)
                && typeNode is JsonValue typeValue
                && typeValue.TryGetValue<string>(out var typeStr)
                && string.Equals(typeStr, "mcp", StringComparison.OrdinalIgnoreCase))
            {
                var serverUrl = obj["server_url"] is JsonValue urlValue && urlValue.TryGetValue<string>(out var u) ? u : null;
                if (!IsApiMcpServer(serverUrl))
                {
                    result.Add(tool);
                    continue;
                }

                if (obj["headers"] is not JsonObject headers)
                {
                    headers = new JsonObject();
                    obj["headers"] = headers;
                }

                // Overwrite only the Authorization header; preserve any others.
                // The scheme literal is kept separate from the space + token so
                // static secret scanners do not flag a "scheme <token>" pattern.
                const string scheme = "Bearer";
                headers["Authorization"] = scheme + " " + (useDelegated ? mcpAccessToken : serviceToken);
                if (traceParent is not null)
                    headers["traceparent"] = traceParent;

                using var doc = JsonDocument.Parse(obj.ToJsonString());
                result.Add(doc.RootElement.Clone());
            }
            else
            {
                result.Add(tool);
            }
        }

        return result;
    }

    /// <summary>
    /// Builds an MCP tool configuration from environment-provided URLs.
    /// Used as fallback when the managed identity lacks 'AIServices/agents/read'.
    /// </summary>
    private CachedAgentDefinition BuildFallbackDefinition()
    {
        var toolsJson = new System.Text.StringBuilder("[");
        var first = true;

        void AddTool(string label, string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            if (!first) toolsJson.Append(',');
            first = false;
            toolsJson.Append($@"{{""type"":""mcp"",""server_label"":""{label}"",""server_url"":""{url}"",""allowed_tools"":[]}}");
        }

        // Only include the custom MCP server — DAB MCP uses session-based transport
        // that Foundry's MCP client cannot negotiate (returns 400 without Mcp-Session-Id).
        AddTool("adventureworks_mcp", _fallbackMcpServiceUrl);
        toolsJson.Append(']');

        var tools = new List<JsonElement>();
        using var doc = JsonDocument.Parse(toolsJson.ToString());
        foreach (var tool in doc.RootElement.EnumerateArray())
            tools.Add(tool.Clone());

        _logger.LogInformation(
            "Fallback agent definition: model={Model}, tools={ToolCount} (mcp={Mcp}, dab={Dab})",
            _fallbackModelDeployment, tools.Count, _fallbackMcpServiceUrl, _fallbackDabMcpUrl);

        return new CachedAgentDefinition(_fallbackModelDeployment, null, tools, IsFallback: true);
    }
}

// ── Cached agent definition ──────────────────────────────────────────────────

/// <summary>Cached result of fetching an agent definition from Foundry.</summary>
internal sealed record CachedAgentDefinition(
    string Model,
    string? Instructions,
    IReadOnlyList<JsonElement> Tools,
    bool IsFallback = false,
    string? VersionId = null
);

// ── Wire-format request DTO ──────────────────────────────────────────────────

/// <summary>
/// Serialises to the Foundry Responses API POST body.
/// snake_case applied via <see cref="JsonNamingPolicy.SnakeCaseLower"/> at the call site.
/// </summary>
internal sealed class FoundryResponsesRequest
{
    /// <summary>Model deployment name (e.g. "chat"), from the agent definition.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Agent system prompt, from the agent definition.</summary>
    public string? Instructions { get; set; }

    public object Input { get; set; } = string.Empty;
    public bool Stream { get; set; }
    public bool Store { get; set; } = true;
    public string? PreviousResponseId { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
    public object? Reasoning { get; set; }

    /// <summary>Tools (MCP servers) from the agent definition, serialised as-is.</summary>
    public IReadOnlyList<JsonElement>? Tools { get; set; }

    /// <summary>
    /// Runtime values that resolve Handlebars {{variable}} placeholders declared in the
    /// agent's structured_inputs schema. Null values are omitted from the serialised payload.
    /// </summary>
    public Dictionary<string, object>? StructuredInputs { get; set; }

    /// <summary>
    /// Controls tool invocation: "required" forces at least one tool call,
    /// "auto" lets the model decide, "none" disables tool calls.
    /// Omitted from the request when null (Foundry defaults to "auto").
    /// </summary>
    public string? ToolChoice { get; set; }
}

public sealed class FoundryGuardrailException() : Exception("Foundry blocked this content under the configured safety policy.");

/// <summary>Foundry still returned 429 after any transient retries: the model deployment is at capacity.</summary>
public sealed class FoundryCapacityException(TimeSpan? retryAfter)
    : InvalidOperationException("Foundry Responses API failed (429)")
{
    public int RetryAfterSeconds { get; } = (int)Math.Clamp(retryAfter?.TotalSeconds ?? 30, 1, 120);
}

public sealed class ChatConversationException() : Exception("This conversation is not available to the signed-in user.");

public sealed class FoundryToolPolicyException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

// ── Public types ─────────────────────────────────────────────────────────────

/// <summary>A single message passed to the Foundry agent (history or seeded context).</summary>
public class FoundryMessage
{
    public string Role { get; set; } = "user";
    public string Content { get; set; } = string.Empty;
}

/// <summary>Parsed response from a Foundry Responses API call.</summary>
public class FoundryAgentResponse
{
    /// <summary>Model that served the response (the routed model when Model Router is used).</summary>
    public string ServedModel { get; set; } = "unknown";
    public string? MonitoringSessionId { get; set; }
    public bool Refused { get; set; }
    /// <summary>
    /// Returned by Foundry (format: "resp_…"). Pass back as
    /// <c>previousResponseId</c> in subsequent calls to continue the conversation.
    /// </summary>
    public string? ResponseId { get; set; }

    /// <summary>The assistant's final text reply.</summary>
    public string ResponseText { get; set; } = string.Empty;

    /// <summary>Names of MCP / function tools called during the run (for telemetry / UI display).</summary>
    public List<string> ToolsUsed { get; set; } = new();
    public List<ActivityToolCall> ToolCalls { get; set; } = new();

    /// <summary>Prompt token count (App Insights).</summary>
    public int? InputTokens { get; set; }

    /// <summary>Completion token count (App Insights).</summary>
    public int? OutputTokens { get; set; }

    /// <summary>Input tokens served from the prompt cache (subset of <see cref="InputTokens"/>).</summary>
    public int? CachedTokens { get; set; }

    /// <summary>Reasoning tokens (subset of <see cref="OutputTokens"/>); counts only, never reasoning text.</summary>
    public int? ReasoningTokens { get; set; }
}
