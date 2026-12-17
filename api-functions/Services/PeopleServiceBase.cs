using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>Shared SQL connection and real-time signalling for People (HR) services.</summary>
public abstract class PeopleServiceBase
{
    public const string PeopleGroup = "people";
    public const string ManufacturingOpsGroup = "manufacturing-ops";

    protected readonly string ConnectionString;
    protected readonly WebPubSubService? WebPubSub;
    protected readonly ILogger Logger;

    protected PeopleServiceBase(string connectionString, WebPubSubService? webPubSub, ILogger logger)
    {
        ConnectionString = connectionString;
        WebPubSub = webPubSub;
        Logger = logger;
    }

    protected async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    /// <summary>Generic invalidation only; the people group never carries IDs or values.</summary>
    protected async Task PublishPeopleChangedAsync()
    {
        if (WebPubSub == null) return;
        try
        {
            await WebPubSub.SendCoalescedAsync(PeopleGroup, "people-changed", new { @event = "people-changed" });
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[People] Real-time notification failed.");
        }
    }

    protected async Task PublishRosterPublishedAsync()
    {
        if (WebPubSub == null) return;
        try
        {
            await WebPubSub.SendToGroupAsync(ManufacturingOpsGroup, new { @event = "roster-published" });
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[People] roster-published notification failed.");
        }
    }

    protected static string Actor(string? user) =>
        string.IsNullOrWhiteSpace(user) ? "system" : user.Trim().Length > 100 ? user.Trim()[..100] : user.Trim();
}
