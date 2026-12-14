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
    ILogger<SimulationMaintenanceFunction> logger)
{
    [Function("SimulationMaintenance_Timer")]
    public async Task Run([TimerTrigger("0 * * * * *", RunOnStartup = true)] TimerInfo timer)
    {
        await StepAsync("agent auto-shutoff", () => agentConfig.EnforceAutoShutoffAsync());
        await StepAsync("proposal expiry", () => proposals.ExpirePendingAsync());
        await StepAsync("finance agent auto-shutoff", () => financeConfig.EnforceAutoShutoffAsync());
        await StepAsync("finance proposal expiry", () => financeProposals.ExpirePendingAsync());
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
