using System.Net;
using System.Text.Json;
using ApiFunctions.Auth;
using api_functions.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace api_functions.Functions;

/// <summary>
/// Finance Manager read model, profitability analytics, manual adjustments and the bounded
/// finance actions shared by people and the AI Finance Manager.
/// GET routes are pure reads (finance.read); adjustments and actions require finance.write.
/// </summary>
public class FinanceFunctions
{
    public const decimal MaxAdjustmentUsd = 10_000_000m;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly FinanceReportingService _reports;
    private readonly FinanceAnalyticsService _analytics;
    private readonly FinanceActionService _actions;
    private readonly BankService _bank;
    private readonly ILogger<FinanceFunctions> _logger;

    public FinanceFunctions(
        FinanceReportingService reports,
        FinanceAnalyticsService analytics,
        FinanceActionService actions,
        BankService bank,
        ILogger<FinanceFunctions> logger)
    {
        _reports = reports;
        _analytics = analytics;
        _actions = actions;
        _bank = bank;
        _logger = logger;
    }

    [Function("FinanceOverview")]
    public async Task<HttpResponseData> Overview(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/overview")] HttpRequestData req)
        => await WriteAsync(req, HttpStatusCode.OK, await _reports.GetOverviewAsync());

    [Function("FinanceCashFlow")]
    public async Task<HttpResponseData> CashFlow(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/cashflow")] HttpRequestData req)
    {
        var bucket = req.Query["bucket"];
        if (bucket is not (null or "" or "auto" or "hour" or "day" or "week"))
            return await ErrorAsync(req, "bucket must be auto, hour, day or week.");
        return await WriteAsync(req, HttpStatusCode.OK,
            await _reports.GetCashFlowAsync(ParseDate(req.Query["from"]), ParseDate(req.Query["to"]), bucket));
    }

    [Function("FinanceBreakdown")]
    public async Task<HttpResponseData> Breakdown(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/breakdown/{dimension}")] HttpRequestData req,
        string dimension)
    {
        if (!FinanceReportingService.Dimensions.ContainsKey(dimension))
            return await ErrorAsync(req, $"dimension must be one of: {string.Join(", ", FinanceReportingService.Dimensions.Keys)}.");
        var direction = req.Query["direction"] ?? "out";
        if (direction is not ("in" or "out"))
            return await ErrorAsync(req, "direction must be 'in' or 'out'.");
        if (!TryParseFilter(req.Query, out var filter, out var error))
            return await ErrorAsync(req, error!);

        var top = int.TryParse(req.Query["top"], out var t) ? t : 10;
        return await WriteAsync(req, HttpStatusCode.OK,
            await _reports.GetBreakdownAsync(dimension, direction, filter, top));
    }

    [Function("FinanceWorkingCapital")]
    public async Task<HttpResponseData> WorkingCapital(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/working-capital")] HttpRequestData req)
        => await WriteAsync(req, HttpStatusCode.OK, await _reports.GetWorkingCapitalAsync());

    [Function("FinanceLedger")]
    public async Task<HttpResponseData> Ledger(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/ledger")] HttpRequestData req)
    {
        if (!TryParseFilter(req.Query, out var filter, out var error))
            return await ErrorAsync(req, error!);
        long? after = long.TryParse(req.Query["after"], out var a) ? a : null;
        var first = int.TryParse(req.Query["first"], out var f) ? f : 50;
        return await WriteAsync(req, HttpStatusCode.OK, await _reports.GetLedgerAsync(filter, after, first));
    }

    [Function("FinanceLedgerEntry")]
    public async Task<HttpResponseData> LedgerEntry(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/ledger/{entryId:long}")] HttpRequestData req,
        long entryId)
    {
        var detail = await _reports.GetLedgerEntryAsync(entryId);
        return detail == null
            ? await WriteAsync(req, HttpStatusCode.NotFound, new { error = "Ledger entry not found." })
            : await WriteAsync(req, HttpStatusCode.OK, detail);
    }

    public sealed record AdjustmentRequest(string? CurrencyCode, decimal Amount, string? Description);

    [Function("FinanceAdjustment")]
    public async Task<HttpResponseData> Adjustment(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/adjustments")] HttpRequestData req,
        FunctionContext context)
    {
        AdjustmentRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<AdjustmentRequest>(req.Body, Json);
        }
        catch (JsonException)
        {
            return await ErrorAsync(req, "Request body must be JSON.");
        }

        if (body == null || body.Amount == 0m || Math.Abs(body.Amount) > MaxAdjustmentUsd)
            return await ErrorAsync(req, $"amount must be non-zero and at most {MaxAdjustmentUsd:N0} in magnitude.");
        var description = body.Description?.Trim();
        if (string.IsNullOrEmpty(description) || description.Length > 300)
            return await ErrorAsync(req, "description is required (max 300 characters).");

        var user = FunctionUser.Current(context);
        try
        {
            var entry = await _bank.PostTransactionAsync(new BankTransactionRequest(
                CurrencyCode: string.IsNullOrWhiteSpace(body.CurrencyCode) ? "USD" : body.CurrencyCode,
                Amount: body.Amount,
                Description: $"Manual adjustment: {description}",
                ReferenceId: $"ADJ-{Guid.NewGuid():N}",
                Category: CashCategories.Adjustment,
                TransactionType: "adjustment",
                SourceType: "Manual",
                EmployeeId: user.BusinessEntityId));
            _logger.LogInformation("[Finance] Manual adjustment {Amount} {Currency} by {Subject}.",
                body.Amount, body.CurrencyCode ?? "USD", user.SubjectId);
            return await WriteAsync(req, HttpStatusCode.Created, entry);
        }
        catch (ArgumentException ex)
        {
            return await ErrorAsync(req, ex.Message);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 51102 or 51103)
        {
            return await ErrorAsync(req, "Unsupported currency.");
        }
    }

    [Function("FinanceProductMargins")]
    public async Task<HttpResponseData> ProductMargins(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/analytics/product-margins")] HttpRequestData req)
    {
        var sort = req.Query["sort"];
        if (!string.IsNullOrEmpty(sort) && !FinanceAnalyticsService.MarginSorts.Contains(sort))
            return await ErrorAsync(req, $"sort must be one of: {string.Join(", ", FinanceAnalyticsService.MarginSorts)}.");
        return await WriteAsync(req, HttpStatusCode.OK, await _analytics.GetProductMarginsAsync(
            ParseDate(req.Query["from"]), ParseDate(req.Query["to"]), sort, Int(req.Query["top"]), Int(req.Query["productCategoryId"])));
    }

    [Function("FinancePromotionPerformance")]
    public async Task<HttpResponseData> PromotionPerformance(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/analytics/promotions")] HttpRequestData req)
        => await WriteAsync(req, HttpStatusCode.OK, await _analytics.GetPromotionPerformanceAsync(
            ParseDate(req.Query["from"]), ParseDate(req.Query["to"]), Int(req.Query["top"])));

    [Function("FinanceShipMethodCosts")]
    public async Task<HttpResponseData> ShipMethodCosts(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/analytics/ship-methods")] HttpRequestData req)
        => await WriteAsync(req, HttpStatusCode.OK, await _analytics.GetShipMethodCostsAsync(
            ParseDate(req.Query["from"]), ParseDate(req.Query["to"])));

    [Function("FinanceStoreProfitability")]
    public async Task<HttpResponseData> StoreProfitability(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/analytics/stores")] HttpRequestData req)
    {
        var sort = req.Query["sort"];
        if (!string.IsNullOrEmpty(sort) && !FinanceAnalyticsService.StoreSorts.Contains(sort))
            return await ErrorAsync(req, $"sort must be one of: {string.Join(", ", FinanceAnalyticsService.StoreSorts)}.");
        return await WriteAsync(req, HttpStatusCode.OK, await _analytics.GetStoreProfitabilityAsync(
            ParseDate(req.Query["from"]), ParseDate(req.Query["to"]), sort, Int(req.Query["top"])));
    }

    [Function("FinancePayrollSummary")]
    public async Task<HttpResponseData> PayrollSummary(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "finance/analytics/payroll")] HttpRequestData req)
        => await WriteAsync(req, HttpStatusCode.OK, await _analytics.GetPayrollSummaryAsync(
            ParseDate(req.Query["from"]), ParseDate(req.Query["to"])));

    [Function("FinanceChangeListPrice")]
    public Task<HttpResponseData> ChangeListPrice(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/actions/list-price")] HttpRequestData req,
        FunctionContext context)
        => ExecuteActionAsync<ListPriceChangeRequest>(req, context, (body, actor) => _actions.ChangeListPriceAsync(body, actor));

    [Function("FinanceDiscontinueProduct")]
    public Task<HttpResponseData> DiscontinueProduct(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/actions/discontinue-product")] HttpRequestData req,
        FunctionContext context)
        => ExecuteActionAsync<DiscontinueProductRequest>(req, context, (body, actor) => _actions.DiscontinueProductAsync(body, actor));

    [Function("FinanceAdjustPromotion")]
    public Task<HttpResponseData> AdjustPromotion(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/actions/promotion")] HttpRequestData req,
        FunctionContext context)
        => ExecuteActionAsync<PromotionAdjustRequest>(req, context, (body, actor) => _actions.AdjustPromotionAsync(body, actor));

    [Function("FinanceSetStoreCreditHold")]
    public Task<HttpResponseData> SetStoreCreditHold(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "finance/actions/store-credit-hold")] HttpRequestData req,
        FunctionContext context)
        => ExecuteActionAsync<StoreCreditHoldRequest>(req, context, (body, actor) => _actions.SetStoreCreditHoldAsync(body, actor));

    internal static string ActorFor(FunctionUser user) =>
        $"{user.Category ?? "user"}:{user.SubjectId ?? user.BusinessEntityId?.ToString() ?? "unknown"}";

    private async Task<HttpResponseData> ExecuteActionAsync<T>(
        HttpRequestData req, FunctionContext context, Func<T, string, Task<FinanceActionResult>> action) where T : class
    {
        T? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync<T>(req.Body, Json);
        }
        catch (JsonException)
        {
            return await ErrorAsync(req, "Request body must be JSON.");
        }
        if (body == null)
            return await ErrorAsync(req, "Request body is required.");

        try
        {
            return await WriteAsync(req, HttpStatusCode.OK, await action(body, ActorFor(FunctionUser.Current(context))));
        }
        catch (FinanceActionException ex)
        {
            return ex.NotFound
                ? await WriteAsync(req, HttpStatusCode.NotFound, new { error = ex.Message })
                : await ErrorAsync(req, ex.Message);
        }
    }

    internal static bool TryParseFilter(System.Collections.Specialized.NameValueCollection q, out LedgerFilter filter, out string? error)
    {
        error = null;
        filter = new LedgerFilter
        {
            Category = Blank(q["category"]),
            Direction = Blank(q["direction"]),
            CurrencyCode = Blank(q["currency"]),
            Channel = Blank(q["channel"]),
            SourceType = Blank(q["sourceType"]),
            Department = Blank(q["department"]),
            TerritoryGroup = Blank(q["territoryGroup"]),
            VendorId = Int(q["vendorId"]),
            ProductId = Int(q["productId"]),
            ProductCategoryId = Int(q["productCategoryId"]),
            ProductSubcategoryId = Int(q["productSubcategoryId"]),
            EmployeeId = Int(q["employeeId"]),
            LocationId = short.TryParse(q["locationId"], out var loc) ? loc : null,
            TerritoryId = Int(q["territoryId"]),
            StoreId = Int(q["storeId"]),
            SalesOrderId = Int(q["salesOrderId"]),
            PurchaseOrderId = Int(q["purchaseOrderId"]),
            WorkOrderId = Int(q["workOrderId"]),
            From = ParseDate(q["from"]),
            To = ParseDate(q["to"]),
            Search = Blank(q["search"]),
        };
        if (filter.Category != null && !CashCategories.All.Contains(filter.Category))
            error = $"category must be one of: {string.Join(", ", CashCategories.All)}.";
        else if (filter.Direction is not (null or "in" or "out"))
            error = "direction must be 'in' or 'out'.";
        else if (filter.Channel != null && filter.Channel.ToUpperInvariant() is not ("B2C" or "B2B"))
            error = "channel must be B2C or B2B.";
        else if (new[] { filter.SourceType, filter.Department, filter.TerritoryGroup, filter.Search }.Any(v => v is { Length: > 100 }))
            error = "text filters must be at most 100 characters.";
        else if (filter.CurrencyCode is { Length: not 3 })
            error = "currency must be a three-letter code.";
        return error == null;

        static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        static int? Int(string? v) => int.TryParse(v, out var i) ? i : null;
    }

    private static int? Int(string? value) => int.TryParse(value, out var i) ? i : null;

    private static DateTime? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;

    private static Task<HttpResponseData> ErrorAsync(HttpRequestData req, string message) =>
        WriteAsync(req, HttpStatusCode.BadRequest, new { error = message });

    private static async Task<HttpResponseData> WriteAsync(HttpRequestData req, HttpStatusCode status, object? body)
    {
        var resp = req.CreateResponse(status);
        resp.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await resp.WriteStringAsync(JsonSerializer.Serialize(body, Json));
        return resp;
    }
}
