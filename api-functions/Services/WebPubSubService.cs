using System.Collections.Concurrent;
using System.Text.Json;
using ApiFunctions.Auth;
using Azure.Identity;
using Azure.Messaging.WebPubSub;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>
/// Sends real-time push notifications to connected browser clients via Azure Web PubSub.
/// All calls are fire-and-forget — push failures are logged but never block the mutation flow.
/// Uses a single hub ("adventureworks") with multiple groups for topic-based routing.
/// </summary>
public class WebPubSubService
{
    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record GroupPolicy(IReadOnlyList<string> RequiredScopes, bool InternalOnly);

    private static readonly IReadOnlyDictionary<string, GroupPolicy> GroupPolicies =
        new Dictionary<string, GroupPolicy>(StringComparer.OrdinalIgnoreCase)
    {
        ["manufacturing-agent"] = new([FunctionScopes.ManufacturingRead], InternalOnly: true),
        ["manufacturing-ops"] = new([FunctionScopes.ManufacturingRead], InternalOnly: true),
        // Admin inventory views read with inventory.read; /api/warehouse/* routes require manufacturing.read.
        ["warehouse"] = new([FunctionScopes.InventoryRead, FunctionScopes.ManufacturingRead], InternalOnly: true),
        ["supply-chain"] = new([FunctionScopes.InventoryRead, FunctionScopes.ManufacturingRead], InternalOnly: true),
        ["orders"] = new([FunctionScopes.OrdersRead, FunctionScopes.ManufacturingRead], InternalOnly: false),
        ["shopping-simulator"] = new([FunctionScopes.AdminRead, FunctionScopes.ManufacturingRead], InternalOnly: true),
        ["reviews"] = new([FunctionScopes.AdminRead], InternalOnly: true),
        ["finance"] = new([FunctionScopes.FinanceRead], InternalOnly: true),
        ["finance-agent"] = new([FunctionScopes.FinanceRead], InternalOnly: true),
        ["people"] = new([FunctionScopes.PeopleRead], InternalOnly: true),
        ["people-agent"] = new([FunctionScopes.PeopleRead], InternalOnly: true),
        ["business-reviews"] = new([FunctionScopes.CollaborationRead], InternalOnly: true),
        ["promotions"] = new([FunctionScopes.AdminRead], InternalOnly: true),
        ["utilities"] = new([FunctionScopes.AdminRead], InternalOnly: true),
    };

    /// <summary>
    /// Resolves the caller's authorized group set from the validated identity and scopes.
    /// Consumer order notifications contain no order-specific data.
    /// </summary>
    public static string[] GetAuthorizedGroups(FunctionUser user)
    {
        if (!user.IsAuthenticated ||
            user.Category is not (UserCategories.Consumer or UserCategories.Employee or UserCategories.Manufacturing) ||
            !user.HasScope(FunctionScopes.RealtimeConnect))
        {
            return [];
        }

        return GroupPolicies
            .Where(entry =>
                (!entry.Value.InternalOnly || user.IsInternal) &&
                entry.Value.RequiredScopes.Any(user.HasScope))
            .Select(entry => entry.Key)
            .ToArray();
    }

    /// <summary>
    /// Consumer-visible orders and cross-domain finance and people messages are invalidation
    /// signals, not data feeds. Never broadcast record-level data through these groups.
    /// </summary>
    public static object SanitizePayloadForGroup(string group, object payload) =>
        group.ToLowerInvariant() switch
        {
            "orders" => new { @event = "orders-changed" },
            "finance" => new { @event = "finance-changed" },
            "people" => new { @event = "people-changed" },
            "people-agent" => new { @event = "people-agent-changed" },
            "business-reviews" => new { @event = "business-reviews-changed" },
            _ => payload,
        };

    private readonly WebPubSubServiceClient? _client;
    private readonly ILogger<WebPubSubService> _logger;

    public WebPubSubService(string? hostName, DefaultAzureCredential credential, ILogger<WebPubSubService> logger)
    {
        _logger = logger;

        if (string.IsNullOrWhiteSpace(hostName))
        {
            _logger.LogWarning("[WebPubSub] WEB_PUBSUB_HOST_NAME is not configured — real-time push is disabled.");
            _client = null;
            return;
        }

        var endpoint = new Uri($"https://{hostName}");
        _client = new WebPubSubServiceClient(endpoint, "adventureworks", credential);
    }

    /// <summary>Whether the service is configured and able to send messages.</summary>
    public bool IsEnabled => _client != null;

    /// <summary>
    /// Sends a JSON message to all clients subscribed to the specified group.
    /// Fire-and-forget: exceptions are caught and logged, never rethrown.
    /// </summary>
    public virtual async Task SendToGroupAsync(string group, object payload)
    {
        if (_client == null) return;

        try
        {
            var json = JsonSerializer.Serialize(SanitizePayloadForGroup(group, payload), JsonOpts);
            await _client.SendToGroupAsync(group, json, Azure.Core.ContentType.ApplicationJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[WebPubSub] Failed to push event to group '{Group}'. Clients will report live updates unavailable.", group);
        }
    }

    /// <summary>Window within which repeated invalidation events for the same key are collapsed.</summary>
    protected virtual TimeSpan CoalesceWindow => TimeSpan.FromSeconds(5);

    private sealed class CoalesceSlot
    {
        public DateTime LastSentUtc = DateTime.MinValue;
        public object? Pending;
        public bool TrailingScheduled;
    }

    private readonly ConcurrentDictionary<string, CoalesceSlot> _coalesceSlots = new();

    /// <summary>
    /// Sends a cache-invalidation event at most once per <see cref="CoalesceWindow"/> per (group, key):
    /// the first event is sent immediately and any further events in the window collapse into one
    /// trailing send carrying the latest payload. Use for high-frequency state-changed notifications
    /// (bulk warehouse/supply/bank writes) so bursts cannot exhaust the Web PubSub Free-tier quota.
    /// </summary>
    public async Task SendCoalescedAsync(string group, string key, object payload)
    {
        var slot = _coalesceSlots.GetOrAdd($"{group}\n{key}", _ => new CoalesceSlot());
        TimeSpan delay;
        lock (slot)
        {
            var now = DateTime.UtcNow;
            var elapsed = now - slot.LastSentUtc;
            if (!slot.TrailingScheduled && elapsed >= CoalesceWindow)
            {
                slot.LastSentUtc = now;
                delay = TimeSpan.Zero;
            }
            else
            {
                slot.Pending = payload;
                if (slot.TrailingScheduled) return;
                slot.TrailingScheduled = true;
                delay = CoalesceWindow - elapsed;
            }
        }

        if (delay <= TimeSpan.Zero)
        {
            await SendToGroupAsync(group, payload);
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            object? latest;
            lock (slot)
            {
                latest = slot.Pending;
                slot.Pending = null;
                slot.TrailingScheduled = false;
                slot.LastSentUtc = DateTime.UtcNow;
            }
            if (latest != null) await SendToGroupAsync(group, latest);
        });
    }

    /// <summary>
    /// Generates a client access URL with permissions to join the specified groups.
    /// Returns null if the service is not configured.
    /// </summary>
    public async Task<Uri?> GetClientAccessUriAsync(FunctionUser user)
    {
        if (_client == null) return null;

        var authorizedGroups = GetAuthorizedGroups(user);
        if (authorizedGroups.Length == 0) return null;

        var uri = await _client.GetClientAccessUriAsync(
            expiresAfter: TimeSpan.FromHours(1),
            groups: authorizedGroups);
        return uri;
    }
}
