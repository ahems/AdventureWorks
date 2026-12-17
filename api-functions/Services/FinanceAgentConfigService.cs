using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Persists the AI Finance Manager configuration (mode, auto-shutoff and cash trigger thresholds)
/// in Azure Table Storage. Mirrors <see cref="ManufacturingAgentConfigService"/>.
/// </summary>
public class FinanceAgentConfigService
{
    internal const string TableName    = "awFinanceAgentConfig";
    private  const string PartitionKey = "config";
    private  const string RowKey       = "finance-agent";

    public const decimal MaxCashFloorUsd = 1_000_000_000m;

    private readonly ILogger<FinanceAgentConfigService> _logger;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _table;

    public FinanceAgentConfigService(ILogger<FinanceAgentConfigService> logger, WebPubSubService publisher,
        TableClient? table = null)
    {
        _logger = logger;
        _publisher = publisher;
        _table = table;
    }

    private static Uri GetTableServiceUri()
    {
        var tableServiceUri = Environment.GetEnvironmentVariable("AzureWebJobsStorage__tableServiceUri");
        if (string.IsNullOrEmpty(tableServiceUri))
        {
            var accountName = Environment.GetEnvironmentVariable("AzureWebJobsStorage__accountName")
                ?? throw new InvalidOperationException("AzureWebJobsStorage__accountName is not configured.");
            tableServiceUri = $"https://{accountName}.table.core.windows.net";
        }
        return new Uri(tableServiceUri);
    }

    private TableClient GetTableClient() =>
        _table ?? new NotifyingTableClient(
            GetTableServiceUri(), TableName, new DefaultAzureCredential(), _publisher, "finance-agent");

    /// <summary>Shared model-capacity pause for the hosted finance agent, stored beside the config row.</summary>
    public ModelCapacityBackoff GetModelBackoff() =>
        new(new TableClient(GetTableServiceUri(), TableName, new DefaultAzureCredential()), TimeProvider.System);

    public async Task<FinanceAgentMode> GetModeAsync() => (await GetConfigAsync()).Mode;

    /// <summary>Returns the effective configuration without writing. Defaults to Off when unset or unreadable.</summary>
    public async Task<FinanceAgentConfig> GetConfigAsync()
    {
        try
        {
            var response = await GetTableClient().GetEntityAsync<FinanceAgentConfigEntity>(PartitionKey, RowKey);
            return Effective(response.Value, DateTimeOffset.UtcNow);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return Effective(new FinanceAgentConfigEntity(), DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[FinanceAgentConfig] Could not read config — defaulting to Off.");
            return Effective(new FinanceAgentConfigEntity(), DateTimeOffset.UtcNow);
        }
    }

    /// <summary>The configuration that applies at <paramref name="now"/> (Off once the shutoff has passed).</summary>
    public static FinanceAgentConfig Effective(FinanceAgentConfigEntity entity, DateTimeOffset now)
    {
        var due = IsShutoffDue(entity, now);
        var mode = Enum.IsDefined(typeof(FinanceAgentMode), entity.Mode) ? (FinanceAgentMode)entity.Mode : FinanceAgentMode.Off;
        return new FinanceAgentConfig(
            due ? FinanceAgentMode.Off : mode,
            due || mode == FinanceAgentMode.Off ? null : entity.AutoShutoffAt,
            ToDecimal(entity.CashFloorUsd),
            entity.MinRunwayDays is >= 1 and <= 90 ? entity.MinRunwayDays : FinanceAgentConfigEntity.DefaultMinRunwayDays,
            entity.CooldownHours is >= 1 and <= 48 ? entity.CooldownHours : FinanceAgentConfigEntity.DefaultCooldownHours,
            entity.LastTriggeredAt);
    }

    private static decimal ToDecimal(double value) =>
        double.IsFinite(value) && value >= 0 && value <= (double)MaxCashFloorUsd
            ? Math.Round((decimal)value, 2) : FinanceAgentConfigEntity.DefaultCashFloorUsd;

    public static bool IsShutoffDue(FinanceAgentConfigEntity entity, DateTimeOffset now) =>
        entity.AutoShutoffAt.HasValue
        && entity.AutoShutoffAt.Value <= now
        && entity.Mode != (int)FinanceAgentMode.Off;

    /// <summary>Persists Off once the scheduled auto-shutoff has passed. Called by the maintenance timer.</summary>
    public async Task<bool> EnforceAutoShutoffAsync()
    {
        var table = GetTableClient();
        FinanceAgentConfigEntity entity;
        try
        {
            entity = (await table.GetEntityAsync<FinanceAgentConfigEntity>(PartitionKey, RowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }

        if (!IsShutoffDue(entity, DateTimeOffset.UtcNow)) return false;

        _logger.LogInformation("[FinanceAgentConfig] Auto-shutoff reached at {At} — switching to Off.",
            entity.AutoShutoffAt!.Value.ToString("u"));
        entity.Mode          = (int)FinanceAgentMode.Off;
        entity.AutoShutoffAt = null;
        try
        {
            await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            return false;
        }
        return true;
    }

    /// <summary>A validated configuration update (see <see cref="TryParseUpdate"/>).</summary>
    public sealed record ConfigUpdate(
        FinanceAgentMode Mode, int? AutoShutoffHours, decimal? CashFloorUsd, int? MinRunwayDays, int? CooldownHours);

    /// <summary>
    /// Validates a PUT body: <c>{mode, autoShutoffHours?(1–72), cashFloorUsd?(≥0), minRunwayDays?(1–90),
    /// cooldownHours?(1–48)}</c>. Returns false with an error message when invalid.
    /// </summary>
    public static bool TryParseUpdate(System.Text.Json.JsonElement body, out ConfigUpdate? update, out string? error)
    {
        update = null;
        error = null;
        if (body.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !body.TryGetProperty("mode", out var modeElement) ||
            modeElement.ValueKind != System.Text.Json.JsonValueKind.Number ||
            !modeElement.TryGetInt32(out var modeValue))
        {
            error = "Body must be JSON with a numeric 'mode' field.";
            return false;
        }
        if (!Enum.IsDefined(typeof(FinanceAgentMode), modeValue))
        {
            error = $"Invalid mode '{modeValue}'. Valid values: 0 (Off), 1 (ReadOnly), 2 (ProposePending), 3 (FullyAutonomous), 4 (Guided).";
            return false;
        }
        if (!TryInt(body, "autoShutoffHours", 1, 72, out var shutoff, ref error) ||
            !TryInt(body, "minRunwayDays", 1, 90, out var runway, ref error) ||
            !TryInt(body, "cooldownHours", 1, 48, out var cooldown, ref error))
            return false;

        decimal? floor = null;
        if (body.TryGetProperty("cashFloorUsd", out var floorElement) && floorElement.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            if (floorElement.ValueKind != System.Text.Json.JsonValueKind.Number ||
                !floorElement.TryGetDecimal(out var value) || value < 0m || value > MaxCashFloorUsd)
            {
                error = $"cashFloorUsd must be a number between 0 and {MaxCashFloorUsd:0}.";
                return false;
            }
            floor = Math.Round(value, 2);
        }
        update = new ConfigUpdate((FinanceAgentMode)modeValue, shutoff, floor, runway, cooldown);
        return true;
    }

    private static bool TryInt(System.Text.Json.JsonElement body, string name, int min, int max, out int? value, ref string? error)
    {
        value = null;
        if (!body.TryGetProperty(name, out var element) || element.ValueKind == System.Text.Json.JsonValueKind.Null)
            return true;
        if (element.ValueKind != System.Text.Json.JsonValueKind.Number || !element.TryGetInt32(out var parsed) ||
            parsed < min || parsed > max)
        {
            error = $"{name} must be an integer between {min} and {max}.";
            return false;
        }
        value = parsed;
        return true;
    }

    /// <summary>
    /// Saves a new mode and thresholds. Omitted thresholds keep their stored values; the
    /// cooldown clock (LastTriggeredAt) is preserved.
    /// </summary>
    public async Task SaveAsync(ConfigUpdate update)
    {
        var table = GetTableClient();
        FinanceAgentConfigEntity entity;
        try
        {
            entity = (await table.GetEntityAsync<FinanceAgentConfigEntity>(PartitionKey, RowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            entity = new FinanceAgentConfigEntity();
        }

        entity.Mode = (int)update.Mode;
        entity.AutoShutoffAt = update.Mode != FinanceAgentMode.Off && update.AutoShutoffHours.HasValue
            ? DateTimeOffset.UtcNow.AddHours(update.AutoShutoffHours.Value)
            : null;
        if (update.CashFloorUsd.HasValue) entity.CashFloorUsd = (double)update.CashFloorUsd.Value;
        if (update.MinRunwayDays.HasValue) entity.MinRunwayDays = update.MinRunwayDays.Value;
        if (update.CooldownHours.HasValue) entity.CooldownHours = update.CooldownHours.Value;
        entity.ETag = ETag.All;
        await table.UpsertEntityAsync(entity, TableUpdateMode.Replace);
        _logger.LogInformation("[FinanceAgentConfig] Saved mode {Mode}, AutoShutoffAt {Shutoff}",
            update.Mode, entity.AutoShutoffAt?.ToString("u") ?? "none");
    }

    /// <summary>True when no review has been triggered within the cooldown window.</summary>
    public static bool CooldownElapsed(FinanceAgentConfig config, DateTimeOffset now) =>
        config.LastTriggeredAt is not { } last || now - last >= TimeSpan.FromHours(config.CooldownHours);

    /// <summary>
    /// Decides whether the cash position needs a review. Returns "cash-floor" when total cash is below
    /// the floor, "runway" when cash is shrinking and the 24-hour burn leaves fewer than
    /// <paramref name="minRunwayDays"/> days, otherwise null.
    /// </summary>
    public static string? EvaluateTrigger(decimal cashUsd, decimal net24hUsd, decimal cashFloorUsd, int minRunwayDays)
    {
        if (cashUsd < cashFloorUsd) return "cash-floor";
        if (net24hUsd < 0m && cashUsd / -net24hUsd < minRunwayDays) return "runway";
        return null;
    }

    /// <summary>
    /// Claims the trigger by stamping LastTriggeredAt with an ETag-conditional update, so concurrent
    /// change batches queue at most one review. Returns false when the mode is Off, the cooldown has
    /// not elapsed, or another writer won the race.
    /// </summary>
    public async Task<bool> TryClaimTriggerAsync(DateTimeOffset now, bool enforceCooldown = true)
    {
        var table = GetTableClient();
        FinanceAgentConfigEntity entity;
        try
        {
            entity = (await table.GetEntityAsync<FinanceAgentConfigEntity>(PartitionKey, RowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
        var config = Effective(entity, now);
        if (config.Mode == FinanceAgentMode.Off || (enforceCooldown && !CooldownElapsed(config, now)))
            return false;

        entity.LastTriggeredAt = now;
        try
        {
            await table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            return false;
        }
    }
}
