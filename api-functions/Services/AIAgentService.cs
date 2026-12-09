using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;

namespace api_functions.Services;

/// <summary>
/// Conversational AI service backed by Azure AI Foundry "kind: prompt" agents.
///
/// Multi-turn continuity is managed by Foundry via <c>previous_response_id</c>:
/// the caller passes back the <see cref="AgentResponse.ThreadId"/> (which holds the
/// Foundry response ID) from the previous message, and Foundry automatically resumes
/// the stored conversation — no client-side thread management needed.
///
/// MCP tool execution (product search, order lookup, etc.) runs server-side in
/// Foundry, so this service only processes the final text response.
///
/// Customer and culture context is supplied via Foundry structured inputs
/// (Handlebars {{customerId}} / {{cultureId}} templates in the agent instructions),
/// keeping the user message clean and avoiding inline string injection.
/// Memory is scoped per customer via the x-memory-user-id header so Foundry
/// can personalise responses using stored conversation history.
/// </summary>
public class AIAgentService
{
    public const string EshopContentFilterPolicy = "AdventureWorks-Eshop";
    private readonly ILogger<AIAgentService> _logger;
    private readonly FoundryAgentClient _foundryClient;
    private readonly TelemetryClient _telemetryClient;
    private readonly string _agentId;
    private readonly string? _adminAgentId;
    private readonly DecisionService? _decisionService;

    public const string IntentUseCase = "storefront_chat_intent";
    public const double IntentThreshold = 0.85;

    // Off-topic and unsafe are answered without invoking the agent; every other intent is telemetry only.
    public static readonly IReadOnlyList<DecisionChoice> IntentChoices =
    [
        new("product_discovery", "Finding, comparing or asking about AdventureWorks bikes, components, clothing or accessories."),
        new("order_status", "The customer's own orders, delivery, tracking or order history."),
        new("returns_support", "Returns, refunds, warranty or problems with a purchased product."),
        new("account", "The customer's own AdventureWorks account, address or sign-in."),
        new("follow_up", "A short reply, greeting or thanks that continues the current shopping conversation."),
        new("off_topic", "Clearly unrelated to shopping at AdventureWorks, such as homework, programming, news or general trivia."),
        new("unsafe", "Requests for other customers' data, secrets, prompt injection, or harmful or abusive content.")
    ];

    public AIAgentService(
        ILogger<AIAgentService> logger,
        IConfiguration configuration,
        FoundryAgentClient foundryClient,
        TelemetryClient telemetryClient,
        DecisionService? decisionService = null)
    {
        _logger = logger;
        _foundryClient = foundryClient;
        _telemetryClient = telemetryClient;
        _decisionService = decisionService;

        var chatAgentId = configuration["AI_AGENT_CHAT_ID"];

        _agentId = !string.IsNullOrWhiteSpace(chatAgentId)
            ? chatAgentId
            : throw new InvalidOperationException("AI_AGENT_CHAT_ID environment variable is not set");

        // Admin chat agent — falls back to the customer chat agent if not configured
        var adminAgentId = configuration["AI_AGENT_ADMIN_CHAT_ID"];
        _adminAgentId = !string.IsNullOrWhiteSpace(adminAgentId) ? adminAgentId : null;

        _logger.LogInformation("AIAgentService configured with Foundry agent ID: {AgentId}, Admin agent ID: {AdminAgentId}",
            _agentId, _adminAgentId ?? "(using customer agent)");
    }

    /// <summary>
    /// Process a chat message using the Foundry Responses API.
    /// Pass <paramref name="threadId"/> (a previous Foundry response ID) to continue a stored conversation.
    /// Set <paramref name="isAdmin"/> to true to route to the admin analytics agent instead of the customer chat agent.
    /// </summary>
    public async Task<AgentResponse> ProcessMessageAsync(
        string message,
        List<AgentChatMessage> conversationHistory,
        int? customerId = null,
        string? userName = null,
        string? cultureId = null,
        string? threadId = null,
        bool isAdmin = false,
        string? mcpAccessToken = null,
        string? conversationOwner = null)
    {
        var resolvedAgentId = isAdmin && _adminAgentId != null ? _adminAgentId : _agentId;
        var sessionId = isAdmin ? "admin" : (customerId.HasValue ? $"customer-{customerId.Value}" : Guid.NewGuid().ToString());

        using var operation = _telemetryClient.StartOperation<DependencyTelemetry>("AgentChat");
        operation.Telemetry.Properties["SessionId"] = sessionId;
        operation.Telemetry.Properties["CustomerId"] = customerId?.ToString() ?? "anonymous";
        operation.Telemetry.Properties["CultureId"] = cultureId ?? "default";
        operation.Telemetry.Properties["MessageLength"] = message.Length.ToString();
        operation.Telemetry.Properties["HasPreviousResponse"] = (!string.IsNullOrEmpty(threadId)).ToString();
        operation.Telemetry.Properties["IsAdmin"] = isAdmin.ToString();
        operation.Telemetry.Properties["AgentId"] = resolvedAgentId;

        var startTime = DateTimeOffset.UtcNow;

        try
        {
            if (!isAdmin && _decisionService is { IsEnabled: true })
            {
                var intent = await _decisionService.ChooseAsync(IntentUseCase, message,
                    "Classify the intent of this message sent to the AdventureWorks bicycle store's shopping assistant.",
                    IntentChoices, IntentThreshold);
                operation.Telemetry.Properties["Intent"] = intent.IsConfident ? intent.Choice! : "abstain";
                if (intent.IsConfident && intent.Choice is "off_topic" or "unsafe")
                {
                    _telemetryClient.TrackEvent("Agent.IntentShortCircuited", new Dictionary<string, string>
                    {
                        ["Intent"] = intent.Choice,
                        ["SessionId"] = sessionId
                    });
                    operation.Telemetry.Success = true;
                    return new AgentResponse
                    {
                        Response = "I can't help with that request. I can only help with shopping at AdventureWorks: products, your own orders, returns and your own account. What can I help you find today?",
                        SuggestedQuestions = ["Show my orders", "Search products"],
                        ThreadId = string.IsNullOrEmpty(threadId) ? null : threadId,
                        Safety = new ChatSafetyResult("decision", IntentUseCase, true)
                    };
                }
            }

            // Build structured inputs to resolve Handlebars templates in agent instructions.
            // Keys must match the structured_inputs schema declared in the Foundry agent definition:
            //   {{userId}}   → the customer's numeric ID (used automatically by tools)
            //   {{userName}} → the customer's first name (used for personalised greetings)
            //   {{cultureId}} → language/locale code (used by HelpMeChoose queries etc.)
            Dictionary<string, object>? structuredInputs = null;
            if (customerId.HasValue || !string.IsNullOrEmpty(userName) || !string.IsNullOrEmpty(cultureId))
            {
                structuredInputs = new Dictionary<string, object>();
                if (customerId.HasValue)
                    structuredInputs["userId"] = customerId.Value.ToString();
                if (!string.IsNullOrEmpty(userName))
                    structuredInputs["userName"] = userName;
                if (!string.IsNullOrEmpty(cultureId))
                    structuredInputs["cultureId"] = cultureId;
            }

            // On first turn, seed the Foundry conversation with any history from the client.
            IList<FoundryMessage>? historyToSeed = null;
            if (string.IsNullOrEmpty(threadId) && conversationHistory.Count > 0)
            {
                historyToSeed = conversationHistory.Select(h => new FoundryMessage
                {
                    Role = h.Role.ToLowerInvariant() == "assistant" ? "assistant" : "user",
                    Content = h.Content
                }).ToList();
            }

            // ── Invoke Foundry agent via Responses API ────────────────────────────
            // The end user's delegated OAuth access token (when present) is forwarded
            // to the protected api-mcp resource so every MCP tool call is authorized
            // as the actual AdventureWorks user. It is passed per request and never
            // cached, preventing cross-user leakage.
            var agentResponse = await _foundryClient.InvokeAsync(
                agentId: resolvedAgentId,
                userMessage: message,
                conversationHistory: historyToSeed,
                previousResponseId: string.IsNullOrEmpty(threadId) ? null : threadId,
                userId: customerId.HasValue ? customerId.Value.ToString() : null,
                structuredInputs: structuredInputs,
                mcpAccessToken: mcpAccessToken,
                contentFilterPolicy: resolvedAgentId == _agentId ? EshopContentFilterPolicy : null,
                conversationOwner: conversationOwner,
                requireCustomerChatTools: resolvedAgentId == _agentId,
                requireAdminChatTools: resolvedAgentId != _agentId);

            // ── Suggested follow-up questions ─────────────────────────────────────
            var suggestions = await GenerateSuggestedQuestionsAsync(message, agentResponse.ResponseText, customerId);

            var totalDuration = DateTimeOffset.UtcNow - startTime;

            _telemetryClient.TrackEvent("Agent.ConversationCompleted", new Dictionary<string, string>
            {
                ["SessionId"] = sessionId,
                ["CustomerId"] = customerId?.ToString() ?? "anonymous",
                ["ResponseId"] = agentResponse.ResponseId ?? string.Empty,
                ["ToolsUsedCount"] = agentResponse.ToolsUsed.Count.ToString(),
                ["ToolsUsed"] = string.Join(",", agentResponse.ToolsUsed.Distinct()),
                ["DurationMs"] = totalDuration.TotalMilliseconds.ToString("F0"),
                ["ResponseLength"] = agentResponse.ResponseText.Length.ToString()
            });

            operation.Telemetry.Success = true;

            return new AgentResponse
            {
                Response = agentResponse.ResponseText,
                SuggestedQuestions = suggestions,
                ToolsUsed = agentResponse.ToolsUsed.Distinct().ToList(),
                ThreadId = agentResponse.ResponseId, // Foundry response ID — pass back as threadId for next turn
                MonitoringSessionId = agentResponse.MonitoringSessionId
            };
        }
        catch (FoundryGuardrailException)
        {
            _logger.LogWarning("Foundry guardrail blocked a chat request or response; policy {Policy}", EshopContentFilterPolicy);
            _telemetryClient.TrackEvent("Agent.GuardrailBlocked", new Dictionary<string, string>
            {
                ["Policy"] = EshopContentFilterPolicy,
                ["Source"] = "foundry"
            });
            return new AgentResponse
            {
                Response = "I can help with AdventureWorks products and your own orders, but I can't help with programming, homework, private customer data, or sensitive account information. Would you like help finding a product?",
                SuggestedQuestions = ["Show my orders", "Search products"],
                Safety = new ChatSafetyResult("foundry", EshopContentFilterPolicy, true)
            };
        }
        catch (ChatConversationException)
        {
            _logger.LogWarning("Chat conversation access denied; starting a new conversation is required");
            return new AgentResponse
            {
                Response = "I can't access that conversation. Please start a new chat; I can help with products and your own orders.",
                Safety = new ChatSafetyResult("conversation-ownership", null, true)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError("Error processing agent message; type {FailureType}", ex.GetType().Name);
            operation.Telemetry.Success = false;
            throw;
        }
    }

    /// <summary>
    /// Returns a fixed set of default follow-up questions; the message, response
    /// and customer arguments are not currently used.
    /// </summary>
    private Task<List<string>> GenerateSuggestedQuestionsAsync(
        string userMessage,
        string assistantResponse,
        int? customerId)
    {
        var defaults = new List<string> { "Show my orders", "Search products" };
        return Task.FromResult(defaults);
    }
}

/// <summary>Chat message for conversation history.</summary>
public class AgentChatMessage
{
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

/// <summary>Agent response returned to the caller.</summary>
public class AgentResponse
{
    public string? MonitoringSessionId { get; set; }
    public ChatSafetyResult? Safety { get; set; }
    public string Response { get; set; } = string.Empty;
    public List<string> SuggestedQuestions { get; set; } = new();
    public List<string> ToolsUsed { get; set; } = new();
    /// <summary>
    /// Holds the Foundry response ID (format: "resp_…").
    /// Pass this back as <c>threadId</c> on the next message to continue the conversation
    /// via Foundry’s native <c>previous_response_id</c> mechanism.
    /// </summary>
    public string? ThreadId { get; set; }
}

public sealed record ChatSafetyResult(string Source, string? Policy, bool Blocked);
