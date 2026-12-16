using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

/// <summary>
/// Daily timekeeping (02:00 UTC): rolls pay periods, generates yesterday's timecards from the published
/// roster (hourly) and standard weekdays (salaried), and asks the AI HR Assistant to review when open
/// exceptions reach the threshold. The enqueuer applies the agent's own config, cool-down and caps.
/// </summary>
public sealed class PeopleTimekeepingTimerFunction(
    TimekeepingService timekeeping,
    IPeopleAgentEnqueuer enqueuer,
    ILogger<PeopleTimekeepingTimerFunction> logger)
{
    [Function("PeopleTimekeeping_Timer")]
    public async Task Run([TimerTrigger("0 0 2 * * *")] TimerInfo timer, FunctionContext context)
    {
        var ct = context.CancellationToken;
        var result = await timekeeping.RunDailyAsync(DateTime.UtcNow.Date.AddDays(-1), ct);
        if (result.OpenExceptions < TimekeepingService.DefaultExceptionThreshold) return;
        try
        {
            await enqueuer.EnqueueAsync("timecard-exceptions",
                $"{result.OpenExceptions} open timecard exception(s) after the daily timekeeping run.", null, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[People] Could not enqueue the timecard-exceptions review.");
        }
    }
}
