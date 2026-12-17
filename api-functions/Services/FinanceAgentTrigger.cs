using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using api_functions.Models;

namespace api_functions.Services;

/// <summary>Queues an AI Finance Manager review when a Finance.Account change crosses a cash threshold.</summary>
public interface IFinanceAgentTrigger
{
    /// <summary>Evaluates the cash position once; never throws for expected skips.</summary>
    Task EvaluateAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the current cash position and queues a manual review; returns the run ID.</summary>
    Task<string> QueueManualReviewAsync(FinanceAgentConfig current, CancellationToken cancellationToken = default);

    /// <summary>Queues an hr-handoff review carrying the AI HR Assistant's hand-off; returns the run ID.</summary>
    Task<string> QueueHandoffReviewAsync(FinanceAgentConfig current, string handoffId, string? summary,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Event-driven trigger for the AI Finance Manager (no timer, no polling). Called by the
/// DatabaseChanges handler when a batch contains a Finance.Account change. Reads the config row first
/// (cheap) and only queries SQL when the agent is on and the cooldown has elapsed. The trigger is
/// claimed with an ETag on the config row, so concurrent batches queue at most one review.
/// </summary>
public sealed class FinanceAgentTrigger(
    string connectionString,
    FinanceAgentConfigService config,
    FinanceAgentRunService runs,
    ILogger<FinanceAgentTrigger> logger) : IFinanceAgentTrigger
{
    internal const string CashPositionSql = """
        SELECT
            CAST(ISNULL((
                SELECT SUM(a.Balance / COALESCE(fx.AverageRate, 1))
                FROM Finance.Account a
                OUTER APPLY (
                    SELECT TOP (1) cr.AverageRate
                    FROM Sales.CurrencyRate cr
                    WHERE a.CurrencyCode <> N'USD' AND cr.FromCurrencyCode = N'USD' AND cr.ToCurrencyCode = a.CurrencyCode
                    ORDER BY cr.CurrencyRateDate DESC) fx), 0) AS decimal(19, 4)) AS CashUsd,
            CAST(ISNULL((
                SELECT SUM(l.AmountUsd)
                FROM Finance.CashLedger l
                WHERE l.OccurredAt >= DATEADD(hour, -24, SYSUTCDATETIME()) AND l.Category <> 'Opening'), 0) AS decimal(19, 4)) AS Net24hUsd;
        """;

    public async Task EvaluateAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var current = await config.GetConfigAsync();
        if (current.Mode == FinanceAgentMode.Off || !FinanceAgentConfigService.CooldownElapsed(current, now))
            return;

        var position = await ReadCashPositionAsync(cancellationToken);
        var trigger = FinanceAgentConfigService.EvaluateTrigger(
            position.CashUsd, position.Net24hUsd, current.CashFloorUsd, current.MinRunwayDays);
        if (trigger is null) return;

        if (!await config.TryClaimTriggerAsync(now))
        {
            logger.LogInformation("[FinanceAgentTrigger] {Trigger} trigger already claimed or cooling down.", trigger);
            return;
        }

        await QueueAsync(trigger, position.CashUsd, current);
    }

    public async Task<string> QueueManualReviewAsync(FinanceAgentConfig current, CancellationToken cancellationToken = default)
    {
        var position = await ReadCashPositionAsync(cancellationToken);
        return await QueueAsync("manual", position.CashUsd, current);
    }

    public async Task<string> QueueHandoffReviewAsync(FinanceAgentConfig current, string handoffId, string? summary,
        CancellationToken cancellationToken = default)
    {
        var position = await ReadCashPositionAsync(cancellationToken);
        return await QueueAsync("hr-handoff", position.CashUsd, current, handoffId, summary);
    }

    private async Task<string> QueueAsync(string trigger, decimal cashUsd, FinanceAgentConfig current,
        string? handoffId = null, string? handoffSummary = null)
    {
        var cash = Math.Round(cashUsd, 2);
        var runId = await runs.CreateRunAsync(trigger, cash, current.CashFloorUsd, current.Mode, handoffId);
        await runs.EnqueueAsync(new FinanceAgentQueueMessage(runId, trigger, cash, current.CashFloorUsd,
            HandoffId: handoffId, HandoffSummary: handoffSummary));
        logger.LogInformation("[FinanceAgentTrigger] Queued {Trigger} review {RunId}.", trigger, runId);
        return runId;
    }

    private async Task<CashPosition> ReadCashPositionAsync(CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(connectionString);
        return await conn.QuerySingleAsync<CashPosition>(
            new CommandDefinition(CashPositionSql, cancellationToken: cancellationToken));
    }

    private sealed record CashPosition(decimal CashUsd, decimal Net24hUsd);
}
