using System.Net.Http.Json;
using System.Text.Json;

namespace AdventureWorks.Services;

/// <summary>
/// Calls the api-functions Finance cash-ledger, analytics and action routes (<c>/api/finance/*</c>) on behalf of MCP tools.
/// Responses are returned as JSON text for the model; failures return a short error object.
/// </summary>
public class FinanceService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public FinanceService(HttpClient http) => _http = http;

    public Task<string> GetOverviewAsync() => GetAsync("api/finance/overview");

    public Task<string> GetCashFlowAsync(string? from, string? to, string? bucket) =>
        GetAsync("api/finance/cashflow" + Query(("from", from), ("to", to), ("bucket", bucket)));

    public Task<string> GetBreakdownAsync(string dimension, string direction, string? category, string? from, string? to, int top) =>
        GetAsync($"api/finance/breakdown/{Uri.EscapeDataString(dimension)}" + Query(
            ("direction", direction), ("category", category), ("from", from), ("to", to), ("top", top.ToString())));

    public Task<string> GetWorkingCapitalAsync() => GetAsync("api/finance/working-capital");

    public Task<string> SearchLedgerAsync(
        string? category, string? direction, int? vendorId, int? productId, int? purchaseOrderId,
        int? salesOrderId, int? workOrderId, string? search, int first) =>
        GetAsync("api/finance/ledger" + Query(
            ("category", category), ("direction", direction), ("vendorId", vendorId?.ToString()),
            ("productId", productId?.ToString()), ("purchaseOrderId", purchaseOrderId?.ToString()),
            ("salesOrderId", salesOrderId?.ToString()), ("workOrderId", workOrderId?.ToString()),
            ("search", search), ("first", Math.Clamp(first, 1, 100).ToString())));

    public Task<string> GetProductMarginsAsync(string? from, string? to, string? sort, int top, int? productCategoryId) =>
        GetAsync("api/finance/analytics/product-margins" + Query(
            ("from", from), ("to", to), ("sort", sort), ("top", Math.Clamp(top, 1, 100).ToString()),
            ("productCategoryId", productCategoryId?.ToString())));

    public Task<string> GetPromotionPerformanceAsync(string? from, string? to, int top) =>
        GetAsync("api/finance/analytics/promotions" + Query(
            ("from", from), ("to", to), ("top", Math.Clamp(top, 1, 100).ToString())));

    public Task<string> GetShipMethodCostsAsync(string? from, string? to) =>
        GetAsync("api/finance/analytics/ship-methods" + Query(("from", from), ("to", to)));

    public Task<string> GetStoreProfitabilityAsync(string? from, string? to, string? sort, int top) =>
        GetAsync("api/finance/analytics/stores" + Query(
            ("from", from), ("to", to), ("sort", sort), ("top", Math.Clamp(top, 1, 100).ToString())));

    public Task<string> GetPayrollSummaryAsync(string? from, string? to) =>
        GetAsync("api/finance/analytics/payroll" + Query(("from", from), ("to", to)));

    public Task<string> ChangeListPriceAsync(int productId, decimal newListPrice, string reason) =>
        PostAsync("api/finance/actions/list-price", new { productId, newListPrice, reason });

    public Task<string> DiscontinueProductAsync(int productId, string reason) =>
        PostAsync("api/finance/actions/discontinue-product", new { productId, reason });

    public Task<string> AdjustPromotionAsync(int specialOfferId, decimal? newDiscountPct, bool endNow, string reason) =>
        PostAsync("api/finance/actions/promotion", new { specialOfferId, newDiscountPct, endNow, reason });

    public Task<string> SetStoreCreditHoldAsync(int storeId, bool creditHold, string reason) =>
        PostAsync("api/finance/actions/store-credit-hold", new { storeId, creditHold, reason });

    public async Task<string> RecordAdjustmentAsync(string currencyCode, decimal amount, string description)
    {
        var resp = await _http.PostAsJsonAsync("api/finance/adjustments",
            new { currencyCode, amount, description }, Json);
        var body = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? body : Error(resp, body);
    }

    private async Task<string> PostAsync(string url, object body)
    {
        var resp = await _http.PostAsJsonAsync(url, body, Json);
        var text = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? text : Error(resp, text);
    }

    private async Task<string> GetAsync(string url)
    {
        var resp = await _http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? body : Error(resp, body);
    }

    private static string Error(HttpResponseMessage resp, string body) =>
        JsonSerializer.Serialize(new
        {
            error = $"Finance API returned {(int)resp.StatusCode}.",
            detail = body.Length > 500 ? body[..500] : body,
        });

    internal static string Query(params (string Key, string? Value)[] pairs)
    {
        var parts = pairs.Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value!)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }
}
