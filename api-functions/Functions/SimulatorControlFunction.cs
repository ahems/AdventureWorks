using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// Coordinated simulator control endpoint.
/// Consolidates the reset operation so all three simulators (manufacturing queue,
/// supply chain and shopping simulator) are cleared together in the correct order.
/// </summary>
public class SimulatorControlFunction
{
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private readonly ILogger<SimulatorControlFunction> _logger;
    private readonly SupplyChainService _supplyChain;
    private readonly ShoppingSimulatorService _shoppingSimulator;

    public SimulatorControlFunction(
        ILogger<SimulatorControlFunction> logger,
        SupplyChainService supplyChain,
        ShoppingSimulatorService shoppingSimulator)
    {
        _logger            = logger;
        _supplyChain       = supplyChain;
        _shoppingSimulator = shoppingSimulator;
    }

    /// <summary>
    /// Resets all simulators in the correct order:
    /// 1. Clear the manufacturing work-order queue (stops in-flight routing operations).
    /// 2. Reset the supply chain (reverts all POs to initial state, re-seeds vendor stock).
    /// 3. Stop the shopping simulator, clear its queue, and reset all counters.
    ///
    /// The Finance cash ledger is an append-only audit trail and is not reset.
    /// </summary>
    [Function("SimulatorsReset")]
    public async Task<HttpResponseData> Reset(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "simulators/reset")]
        HttpRequestData req)
    {
        _logger.LogWarning("[SimulatorControl] Full simulator reset requested from {IP}",
            req.Headers.TryGetValues("X-Forwarded-For", out var fwd) ? string.Join(", ", fwd) : "unknown");

        var steps = new List<string>();
        var failed = false;

        // Step 1 — Clear manufacturing queue
        try
        {
            var queueClient = await ManufacturingControlFunction.GetQueueClientAsync();
            await queueClient.ClearMessagesAsync();
            steps.Add("Manufacturing queue cleared.");
            _logger.LogInformation("[SimulatorControl] Step 1 complete: manufacturing queue cleared.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SimulatorControl] Step 1 failed: could not clear manufacturing queue.");
            steps.Add("Manufacturing queue clear failed.");
            failed = true;
        }

        // Step 2 — Reset supply chain
        try
        {
            await _supplyChain.ResetAsync();
            steps.Add("Supply chain reset. Vendor stock re-seeded.");
            _logger.LogInformation("[SimulatorControl] Step 2 complete: supply chain reset.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SimulatorControl] Step 2 failed: could not reset supply chain.");
            steps.Add("Supply chain reset failed.");
            failed = true;
        }

        // Step 3 — Stop shopping simulator and clear its queue and stats
        try
        {
            await _shoppingSimulator.ResetStateAsync();
            steps.Add("Shopping simulator stopped, queue cleared, and counters reset.");
            _logger.LogInformation("[SimulatorControl] Step 3 complete: shopping simulator reset.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SimulatorControl] Step 3 failed: could not reset shopping simulator.");
            steps.Add("Shopping simulator reset failed.");
            failed = true;
        }

        var resp = req.CreateResponse(failed ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        resp.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await resp.WriteStringAsync(JsonSerializer.Serialize(new
        {
            message    = failed ? "Simulator reset incomplete." : "Simulator reset complete.",
            steps,
            resetAtUtc = DateTimeOffset.UtcNow,
        }, _json));
        return resp;
    }
}
