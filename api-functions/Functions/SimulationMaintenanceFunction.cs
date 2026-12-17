using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

/// <summary>
/// Table-backed upkeep for manufacturing- and finance-agent auto-shutoff and proposal expiry.
/// SQL-backed simulators initialize on explicit user operations instead of on a timer.
/// </summary>
public sealed class SimulationMaintenanceFunction(
    ManufacturingAgentConfigService agentConfig,
    ManufacturingProposalService proposals,
    FinanceAgentConfigService financeConfig,
    FinanceProposalService financeProposals,
    TimekeepingService timekeeping,
    ILogger<SimulationMaintenanceFunction> logger)
{
    private static DateTime _lastTimecardPrune = DateTime.MinValue;

    [Function("SimulationMaintenance_Timer")]
    public async Task Run([TimerTrigger("0 * * * * *", RunOnStartup = true)] TimerInfo timer)
    {
        await StepAsync("agent auto-shutoff", () => agentConfig.EnforceAutoShutoffAsync());
        await StepAsync("proposal expiry", () => proposals.ExpirePendingAsync());
        await StepAsync("finance agent auto-shutoff", () => financeConfig.EnforceAutoShutoffAsync());
        await StepAsync("finance proposal expiry", () => financeProposals.ExpirePendingAsync());

        // Timecard retention (120 days): at most once per UTC day per instance, from 03:00.
        var now = DateTime.UtcNow;
        if (now.Hour >= 3 && _lastTimecardPrune < now.Date)
        {
            _lastTimecardPrune = now.Date;
            await StepAsync("timecard retention", () => timekeeping.PruneAsync(now));
        }
    }

    private async Task StepAsync(string name, Func<Task> step)
    {
        try
        {
            await step();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[SimulationMaintenance] {Step} failed; it is retried on the next run.", name);
        }
    }
}
