using Azure;
using Azure.Data.Tables;

namespace api_functions.Models;

/// <summary>AI Finance Manager autonomy mode. Stored as int in Table Storage.</summary>
public enum FinanceAgentMode
{
    /// <summary>Agent is disabled; no reviews are queued and no tokens are consumed. Default.</summary>
    Off = 0,

    /// <summary>Agent analyses finances and reports findings only.</summary>
    ReadOnly = 1,

    /// <summary>Agent recommends actions; each becomes a proposal a person must approve.</summary>
    ProposePending = 2,

    /// <summary>Agent executes bounded finance actions itself through the finance MCP tools.</summary>
    FullyAutonomous = 3,

    /// <summary>
    /// Runs the hosted agent as <see cref="ProposePending"/>; a Decision model then triages each
    /// proposal (confident skips are auto-rejected, everything else waits for a person).
    /// </summary>
    Guided = 4
}

/// <summary>
/// Single configuration row for the AI Finance Manager.
/// Table awFinanceAgentConfig, PartitionKey = "config", RowKey = "finance-agent".
/// </summary>
public class FinanceAgentConfigEntity : ITableEntity
{
    public const decimal DefaultCashFloorUsd = 0m;
    public const int DefaultMinRunwayDays = 7;
    public const int DefaultCooldownHours = 6;

    public string PartitionKey { get; set; } = "config";
    public string RowKey       { get; set; } = "finance-agent";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; } = ETag.All;

    /// <summary>Stored as int; cast to/from <see cref="FinanceAgentMode"/>.</summary>
    public int Mode { get; set; } = (int)FinanceAgentMode.Off;

    /// <summary>When set, the mode is switched to Off at this UTC time.</summary>
    public DateTimeOffset? AutoShutoffAt { get; set; }

    /// <summary>Table Storage has no decimal type, so the floor is stored as a double.</summary>
    public double CashFloorUsd { get; set; } = (double)DefaultCashFloorUsd;

    public int MinRunwayDays { get; set; } = DefaultMinRunwayDays;

    public int CooldownHours { get; set; } = DefaultCooldownHours;

    /// <summary>Last time a cash trigger (or manual run) queued a review; drives the cooldown.</summary>
    public DateTimeOffset? LastTriggeredAt { get; set; }
}

/// <summary>Effective finance agent configuration at a point in time.</summary>
public sealed record FinanceAgentConfig(
    FinanceAgentMode Mode,
    DateTimeOffset? AutoShutoffAt,
    decimal CashFloorUsd,
    int MinRunwayDays,
    int CooldownHours,
    DateTimeOffset? LastTriggeredAt);
