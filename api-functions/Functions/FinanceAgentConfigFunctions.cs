using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using api_functions.Models;
using api_functions.Services;

namespace api_functions.Functions;

/// <summary>
/// AI Finance Manager autonomy mode and trigger thresholds.
/// GET /api/finance/agent-config is a pure read (also consumed by api-mcp's FinanceAutonomyGuard);
/// PUT /api/finance/agent-config validates and saves the mode, auto-shutoff and thresholds.
/// </summary>
public class FinanceAgentConfigFunctions(
    ILogger<FinanceAgentConfigFunctions> logger,
    FinanceAgentConfigService configService,
    WebPubSubService webPubSub)
{
    [Function(nameof(GetFinanceAgentConfig))]
    public async Task<HttpResponseData> GetFinanceAgentConfig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/agent-config")] HttpRequestData req)
    {
        var config = await configService.GetConfigAsync();
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, ToDto(config));
    }

    [Function(nameof(PutFinanceAgentConfig))]
    public async Task<HttpResponseData> PutFinanceAgentConfig(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "finance/agent-config")] HttpRequestData req)
    {
        FinanceAgentConfigService.ConfigUpdate? update;
        try
        {
            using var doc = await JsonDocument.ParseAsync(req.Body);
            if (!FinanceAgentConfigService.TryParseUpdate(doc.RootElement, out update, out var error))
                return await FinanceAgentHttp.ErrorAsync(req, error!);
        }
        catch (JsonException)
        {
            return await FinanceAgentHttp.ErrorAsync(req, "Body must be JSON with a numeric 'mode' field.");
        }

        await configService.SaveAsync(update!);
        var saved = await configService.GetConfigAsync();
        logger.LogInformation("[FinanceAgentConfig] Mode updated to {Mode}, auto-shutoff {ShutoffAt}",
            saved.Mode, saved.AutoShutoffAt?.ToString("O") ?? "none");

        await webPubSub.SendToGroupAsync(FinanceAgentQueueTrigger.Group, new
        {
            @event    = "config-changed",
            mode      = (int)saved.Mode,
            modeLabel = saved.Mode.ToString(),
        });
        return await FinanceAgentHttp.WriteAsync(req, HttpStatusCode.OK, ToDto(saved));
    }

    /// <summary>The exact GET shape FinanceAutonomyGuard validates.</summary>
    internal static object ToDto(FinanceAgentConfig config) => new
    {
        mode            = (int)config.Mode,
        modeLabel       = config.Mode.ToString(),
        isAgentActive   = config.Mode != FinanceAgentMode.Off,
        autoShutoffAt   = config.AutoShutoffAt?.ToString("O"),
        cashFloorUsd    = config.CashFloorUsd,
        minRunwayDays   = config.MinRunwayDays,
        cooldownHours   = config.CooldownHours,
        lastTriggeredAt = config.LastTriggeredAt?.ToString("O"),
    };
}

/// <summary>camelCase JSON writers shared by the finance agent HTTP functions.</summary>
internal static class FinanceAgentHttp
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    internal static async Task<HttpResponseData> WriteAsync(HttpRequestData req, HttpStatusCode status, object? body)
    {
        var resp = req.CreateResponse(status);
        resp.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await resp.WriteStringAsync(JsonSerializer.Serialize(body, Json));
        return resp;
    }

    internal static Task<HttpResponseData> ErrorAsync(HttpRequestData req, string message,
        HttpStatusCode status = HttpStatusCode.BadRequest) =>
        WriteAsync(req, status, new { error = message });
}
