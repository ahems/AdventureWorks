using System.ComponentModel;
using AdventureWorks.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AdventureWorks.Tools;

[McpServerToolType]
public class SimulatorMcpTools
{
    private readonly SimulatorService _simulator;

    public SimulatorMcpTools(SimulatorService simulator)
    {
        _simulator       = simulator;
    }

    [McpServerTool]
    [Description("Reset ALL simulators together in the correct order: (1) clears the manufacturing work-order queue, (2) resets the supply chain and re-seeds vendor stock, (3) stops the shopping simulator and clears its queue and counters. The Finance cash ledger is an append-only audit trail and is not reset. WARNING: vendor stock levels, in-flight work orders and shopping simulator state will be permanently cleared.")]
    public async Task<string> ResetAllSimulators(
        McpServer server,
        RequestContext<CallToolRequestParams> context,
        [Description("Set to true to skip confirmation (for programmatic/autonomous callers).")] bool confirmed = false)
    {
        // MRTR confirmation for interactive clients
        if (!confirmed)
        {
            if (context.Params?.InputResponses?.TryGetValue("confirm", out var response) is true)
            {
                var result = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
                if (result?.IsAccepted is not true)
                    return "Reset cancelled by user.";
            }
            else if (server.IsMrtrSupported)
            {
                throw new InputRequiredException(
                    inputRequests: new Dictionary<string, InputRequest>
                    {
                        ["confirm"] = InputRequest.ForElicitation(new ElicitRequestParams
                        {
                            Message = "This will permanently clear ALL transaction history, vendor stock levels, and in-flight work orders across all three simulators. Are you sure?",
                            RequestedSchema = new()
                            {
                                Properties =
                                {
                                    ["confirm"] = new ElicitRequestParams.StringSchema
                                    {
                                        Title = "Confirm reset",
                                        Description = "Accept to proceed with the full reset.",
                                    },
                                },
                            },
                        })
                    },
                    requestState: "reset-all");
            }
            else
            {
                return "This is a destructive operation. Resend with confirmed=true to proceed.";
            }
        }

        return await _simulator.ResetAllSimulatorsAsync();
    }
}
