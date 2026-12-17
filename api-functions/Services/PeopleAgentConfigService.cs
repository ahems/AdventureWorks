using System.Globalization;
using CultureInfo = System.Globalization.CultureInfo;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>
/// Persists the AI HR Assistant configuration in Azure Table Storage (awPeopleAgentConfig).
/// Mirrors <see cref="FinanceAgentConfigService"/>; the same table also holds the shared model-capacity
/// backoff, the daily run counter (maxRunsPerDay) and per-location coverage cool-downs.
/// </summary>
public class PeopleAgentConfigService
{
    internal const string TableName    = "awPeopleAgentConfig";
    private  const string PartitionKey = "config";
    private  const string RowKey       = "people-agent";
    private  const string DailyPartition = "daily";
    private  const string CooldownPartition = "cooldown";

    public const decimal MaxCostThresholdUsd = 1_000_000_000m;

    private readonly ILogger<PeopleAgentConfigService> _logger;
    private readonly WebPubSubService _publisher;
    private readonly TableClient? _table;

    public PeopleAgentConfigService(ILogger<PeopleAgentConfigService> logger, WebPubSubService publisher,
        TableClient? table = null)
    {
        _logger = logger;
        _publisher = publisher;
        _table = table;
    }

    internal static Uri GetTableServiceUri()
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
            GetTableServiceUri(), TableName, new DefaultAzureCredential(), _publisher, PeopleAgentRunService.Group);

    // Counters and cool-downs are bookkeeping, not user-visible state; no change event.
    private TableClient GetQuietTableClient() =>
        _table ?? new TableClient(GetTableServiceUri(), TableName, new DefaultAzureCredential());

    /// <summary>Shared model-capacity pause for the hosted people agent (row config/model-backoff).</summary>
    public virtual ModelCapacityBackoff GetModelBackoff() => new(GetQuietTableClient(), TimeProvider.System);

    /// <summary>Returns the effective configuration without writing; defaults only when unset.</summary>
    public virtual async Task<PeopleAgentConfig> GetConfigAsync()
    {
        try
        {
            var response = await GetTableClient().GetEntityAsync<PeopleAgentConfigEntity>(PartitionKey, RowKey);
            return Effective(response.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return Effective(new PeopleAgentConfigEntity());
        }
    }

    /// <summary>Normalises a stored row; out-of-range values fall back to their defaults.</summary>
    public static PeopleAgentConfig Effective(PeopleAgentConfigEntity e)
    {
        var mode = Enum.IsDefined(typeof(PeopleAgentMode), e.Mode) ? (PeopleAgentMode)e.Mode : PeopleAgentMode.ProposePending;
        var cost = double.IsFinite(e.CostHandoffThresholdUsd) && e.CostHandoffThresholdUsd >= 0 &&
            e.CostHandoffThresholdUsd <= (double)MaxCostThresholdUsd
            ? Math.Round((decimal)e.CostHandoffThresholdUsd, 2)
            : (decimal)PeopleAgentConfigEntity.DefaultCostHandoffThresholdUsd;
        return new PeopleAgentConfig(
            mode, e.Enabled,
            new PeopleAgentTriggers(e.TriggerTimecardExceptions, e.TriggerCoverageGap, e.TriggerFinanceHandoff, e.TriggerWeeklyRoster),
            e.AcceptFinanceHandoffs,
            e.ExceptionThreshold is >= 1 and <= 1000 ? e.ExceptionThreshold : PeopleAgentConfigEntity.DefaultExceptionThreshold,
            cost,
            e.MaxRunsPerDay is >= 1 and <= 100 ? e.MaxRunsPerDay : PeopleAgentConfigEntity.DefaultMaxRunsPerDay,
            e.CoverageCooldownHours is >= 1 and <= 168 ? e.CoverageCooldownHours : PeopleAgentConfigEntity.DefaultCoverageCooldownHours,
            e.UpdatedBy, e.UpdatedAt,
            e.FinanceCollaboration is { } policy
                ? Enum.IsDefined((FinanceHandoffPolicy)policy) ? (FinanceHandoffPolicy)policy : FinanceHandoffPolicy.Disabled
                : null,
            e.AcceptManufacturingRequests);
    }

    /// <summary>A validated partial update; null fields keep their stored values.</summary>
    public sealed record ConfigUpdate(
        PeopleAgentMode? Mode, bool? Enabled, bool? TimecardExceptions, bool? CoverageGap, bool? FinanceHandoff,
        bool? WeeklyRoster, bool? AcceptFinanceHandoffs, int? ExceptionThreshold, decimal? CostHandoffThresholdUsd,
        int? MaxRunsPerDay, int? CoverageCooldownHours, FinanceHandoffPolicy? FinanceCollaboration = null,
        bool? AcceptManufacturingRequests = null);

    /// <summary>
    /// Validates a PUT body shaped like PeopleAgentConfig: <c>{mode?, enabled?, triggers?:{timecardExceptions?,
    /// coverageGap?, financeHandoff?, weeklyRoster?}, acceptFinanceHandoffs?, exceptionThreshold?(1–1000),
    /// costHandoffThresholdUsd?(≥0), maxRunsPerDay?(1–100), coverageCooldownHours?(1–168)}</c>.
    /// <c>mode</c> accepts the label or its number. Read-only fields (updatedBy/updatedAt, triggers.manual) are ignored.
    /// </summary>
    public static bool TryParseUpdate(JsonElement body, out ConfigUpdate? update, out string? error)
    {
        update = null;
        error = null;
        if (body.ValueKind != JsonValueKind.Object)
        {
            error = "Body must be a JSON object.";
            return false;
        }

        PeopleAgentMode? mode = null;
        if (body.TryGetProperty("mode", out var m) && m.ValueKind != JsonValueKind.Null)
        {
            if (m.ValueKind == JsonValueKind.String && Enum.TryParse<PeopleAgentMode>(m.GetString(), false, out var parsed) &&
                Enum.IsDefined(parsed) && !int.TryParse(m.GetString(), out _))
                mode = parsed;
            else if (m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) && Enum.IsDefined(typeof(PeopleAgentMode), n))
                mode = (PeopleAgentMode)n;
            else
            {
                error = "mode must be 'ReadOnly', 'ProposePending' or 'FullyAutonomous'.";
                return false;
            }
        }

        bool? timecard = null, coverage = null, finance = null, weekly = null;
        if (body.TryGetProperty("triggers", out var t) && t.ValueKind != JsonValueKind.Null)
        {
            if (t.ValueKind != JsonValueKind.Object ||
                !TryBool(t, "timecardExceptions", out timecard, ref error) ||
                !TryBool(t, "coverageGap", out coverage, ref error) ||
                !TryBool(t, "financeHandoff", out finance, ref error) ||
                !TryBool(t, "weeklyRoster", out weekly, ref error))
            {
                error ??= "triggers must be an object of booleans.";
                return false;
            }
        }

        if (!TryBool(body, "enabled", out var enabled, ref error) ||
            !TryBool(body, "acceptFinanceHandoffs", out var accept, ref error) ||
            !TryBool(body, "acceptManufacturingRequests", out var manufacturing, ref error) ||
            !TryInt(body, "exceptionThreshold", 1, 1000, out var threshold, ref error) ||
            !TryInt(body, "maxRunsPerDay", 1, 100, out var maxRuns, ref error) ||
            !TryInt(body, "coverageCooldownHours", 1, 168, out var cooldown, ref error))
            return false;

        FinanceHandoffPolicy? collaboration = null;
        if (body.TryGetProperty("financeCollaboration", out var policy) && policy.ValueKind != JsonValueKind.Null)
        {
            collaboration = policy.ValueKind == JsonValueKind.String ? policy.GetString() switch
            {
                nameof(FinanceHandoffPolicy.Disabled) => FinanceHandoffPolicy.Disabled,
                nameof(FinanceHandoffPolicy.ManualOnly) => FinanceHandoffPolicy.ManualOnly,
                nameof(FinanceHandoffPolicy.AutomaticAndManual) => FinanceHandoffPolicy.AutomaticAndManual,
                _ => null,
            } : null;
            if (collaboration is null || finance.HasValue || accept.HasValue)
            {
                error = "Use financeCollaboration (Disabled, ManualOnly or AutomaticAndManual) without legacy Finance hand-off switches.";
                return false;
            }
        }

        decimal? cost = null;
        if (body.TryGetProperty("costHandoffThresholdUsd", out var c) && c.ValueKind != JsonValueKind.Null)
        {
            if (c.ValueKind != JsonValueKind.Number || !c.TryGetDecimal(out var value) || value < 0m || value > MaxCostThresholdUsd)
            {
                error = $"costHandoffThresholdUsd must be a number between 0 and {MaxCostThresholdUsd:0}.";
                return false;
            }
            cost = Math.Round(value, 2);
        }

        update = new ConfigUpdate(mode, enabled, timecard, coverage, finance, weekly, accept, threshold, cost, maxRuns,
            cooldown, collaboration, manufacturing);
        return true;
    }

    private static bool TryBool(JsonElement body, string name, out bool? value, ref string? error)
    {
        value = null;
        if (!body.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null) return true;
        if (e.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"{name} must be a boolean.";
            return false;
        }
        value = e.GetBoolean();
        return true;
    }

    private static bool TryInt(JsonElement body, string name, int min, int max, out int? value, ref string? error)
    {
        value = null;
        if (!body.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null) return true;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var parsed) || parsed < min || parsed > max)
        {
            error = $"{name} must be an integer between {min} and {max}.";
            return false;
        }
        value = parsed;
        return true;
    }

    /// <summary>Applies a validated update to a stored row.</summary>
    public static void Apply(PeopleAgentConfigEntity e, ConfigUpdate u, string actor, DateTimeOffset now)
    {
        if (u.Mode.HasValue) e.Mode = (int)u.Mode.Value;
        if (u.Enabled.HasValue) e.Enabled = u.Enabled.Value;
        if (u.TimecardExceptions.HasValue) e.TriggerTimecardExceptions = u.TimecardExceptions.Value;
        if (u.CoverageGap.HasValue) e.TriggerCoverageGap = u.CoverageGap.Value;
        if (u.FinanceHandoff.HasValue) e.TriggerFinanceHandoff = u.FinanceHandoff.Value;
        if (u.WeeklyRoster.HasValue) e.TriggerWeeklyRoster = u.WeeklyRoster.Value;
        if (u.AcceptFinanceHandoffs.HasValue) e.AcceptFinanceHandoffs = u.AcceptFinanceHandoffs.Value;
        if (u.FinanceHandoff.HasValue || u.AcceptFinanceHandoffs.HasValue) e.FinanceCollaboration = null;
        if (u.FinanceCollaboration is { } policy)
        {
            e.FinanceCollaboration = (int)policy;
            e.AcceptFinanceHandoffs = e.TriggerFinanceHandoff = policy == FinanceHandoffPolicy.AutomaticAndManual;
        }
        if (u.AcceptManufacturingRequests is { } manufacturing) e.AcceptManufacturingRequests = manufacturing;
        if (u.ExceptionThreshold.HasValue) e.ExceptionThreshold = u.ExceptionThreshold.Value;
        if (u.CostHandoffThresholdUsd.HasValue) e.CostHandoffThresholdUsd = (double)u.CostHandoffThresholdUsd.Value;
        if (u.MaxRunsPerDay.HasValue) e.MaxRunsPerDay = u.MaxRunsPerDay.Value;
        if (u.CoverageCooldownHours.HasValue) e.CoverageCooldownHours = u.CoverageCooldownHours.Value;
        e.UpdatedBy = actor.Length > 200 ? actor[..200] : actor;
        e.UpdatedAt = now;
    }

    public async Task SaveAsync(ConfigUpdate update, string actor)
    {
        var table = GetTableClient();
        PeopleAgentConfigEntity entity;
        try
        {
            entity = (await table.GetEntityAsync<PeopleAgentConfigEntity>(PartitionKey, RowKey)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            entity = new PeopleAgentConfigEntity();
        }
        Apply(entity, update, actor, DateTimeOffset.UtcNow);
        entity.ETag = ETag.All;
        await table.UpsertEntityAsync(entity, TableUpdateMode.Replace);
        if (update.Enabled.HasValue || update.FinanceCollaboration.HasValue || update.FinanceHandoff.HasValue ||
            update.AcceptFinanceHandoffs.HasValue)
            await _publisher.SendToGroupAsync("finance-agent", new { @event = "hr-review-changed" });
        if (update.Enabled.HasValue || update.AcceptManufacturingRequests.HasValue)
            await _publisher.SendToGroupAsync("manufacturing-ops", new { @event = "hr-review-changed" });
        _logger.LogInformation("[PeopleAgentConfig] Saved mode {Mode}, enabled {Enabled}",
            (PeopleAgentMode)entity.Mode, entity.Enabled);
    }

    /// <summary>
    /// Counts one run against today's (UTC) <c>maxRunsPerDay</c> budget with an ETag-conditional
    /// increment. Returns false when the budget is spent.
    /// </summary>
    public virtual async Task<bool> TryConsumeDailyRunAsync(int maxRunsPerDay, DateTimeOffset now)
    {
        var table = GetQuietTableClient();
        var key = now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            TableEntity row;
            try
            {
                row = (await table.GetEntityAsync<TableEntity>(DailyPartition, key)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                try
                {
                    await table.AddEntityAsync(new TableEntity(DailyPartition, key) { ["Count"] = 1 });
                    return true;
                }
                catch (RequestFailedException add) when (add.Status == 409) { continue; }
            }
            var count = row.GetInt32("Count") ?? 0;
            if (count >= maxRunsPerDay) return false;
            row["Count"] = count + 1;
            try
            {
                await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 412) { }
        }
        return false;
    }

    /// <summary>
    /// Claims the coverage-gap cool-down for a location (row <c>cooldown/{locationId}-{yyyyMMdd}</c>).
    /// Returns false when this location already triggered today, or within <paramref name="cooldownHours"/>.
    /// </summary>
    public virtual async Task<bool> TryClaimCoverageCooldownAsync(int locationId, int cooldownHours, DateTimeOffset now)
    {
        var table = GetQuietTableClient();
        var yesterday = CooldownKey(locationId, now.AddDays(-1));
        try
        {
            var previous = (await table.GetEntityAsync<TableEntity>(CooldownPartition, yesterday)).Value;
            if (previous.GetDateTimeOffset("LastTriggeredAt") is { } last && now - last < TimeSpan.FromHours(cooldownHours))
                return false;
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }

        try
        {
            await table.AddEntityAsync(new TableEntity(CooldownPartition, CooldownKey(locationId, now))
            {
                ["LastTriggeredAt"] = now,
            });
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            return false;
        }
    }

    internal static string CooldownKey(int locationId, DateTimeOffset at) =>
        $"{locationId.ToString(CultureInfo.InvariantCulture)}-{at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>The PeopleAgentConfig wire shape (spec E).</summary>
    public static object ToDto(PeopleAgentConfig c) => new
    {
        mode = c.Mode.ToString(),
        enabled = c.Enabled,
        triggers = new
        {
            manual = true,
            timecardExceptions = c.Triggers.TimecardExceptions,
            coverageGap = c.Triggers.CoverageGap,
            financeHandoff = c.Triggers.FinanceHandoff,
            weeklyRoster = c.Triggers.WeeklyRoster,
        },
        acceptFinanceHandoffs = c.AcceptFinanceHandoffs,
        financeCollaboration = c.FinancePolicy.ToString(),
        acceptManufacturingRequests = c.AcceptManufacturingRequests,
        exceptionThreshold = c.ExceptionThreshold,
        costHandoffThresholdUsd = c.CostHandoffThresholdUsd,
        maxRunsPerDay = c.MaxRunsPerDay,
        coverageCooldownHours = c.CoverageCooldownHours,
        updatedBy = c.UpdatedBy,
        updatedAt = c.UpdatedAt?.ToString("O"),
    };
}
