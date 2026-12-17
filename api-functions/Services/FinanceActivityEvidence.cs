using System.Text.Json;

namespace api_functions.Services;

/// <summary>
/// Projects public evidence from hosted finance agent responses with the shared
/// <see cref="ManufacturingActivityEvidence"/> projection, using the finance tool whitelist.
/// </summary>
public static class FinanceActivityEvidence
{
    public static readonly IReadOnlySet<string> ReadTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_finance_overview", "get_cash_flow", "get_cash_breakdown", "get_working_capital",
        "search_cash_ledger", "get_product_margins", "get_promotion_performance", "get_ship_method_costs",
        "get_store_profitability", "get_payroll_summary",
    };

    /// <summary>Bounded actions; record_cash_adjustment is human-only and deliberately excluded.</summary>
    public static readonly IReadOnlySet<string> ActionTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "change_product_list_price", "discontinue_product", "adjust_promotion", "set_store_credit_hold",
    };

    public static readonly IReadOnlySet<string> SafeResponseTools =
        new HashSet<string>(ReadTools.Concat(ActionTools), StringComparer.Ordinal);

    /// <summary>Aggregate finance fields only; no names, emails, addresses or individual pay.</summary>
    public static readonly IReadOnlySet<string> SafeFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "productId", "productCategoryId", "specialOfferId", "storeId", "accountId", "entryId", "shipMethodId",
        "listPrice", "standardCost", "newListPrice", "discountPct", "newDiscountPct", "units", "orders",
        "revenueUsd", "costUsd", "grossProfitUsd", "grossMarginPct", "listMarginPct", "discountUsd", "netRevenueUsd",
        "freightUsd", "totalRevenueUsd", "totalCashUsd", "cashUsd", "balanceUsd", "inflowUsd", "outflowUsd",
        "netUsd", "netChangeUsd", "amountUsd", "receivablesUsd", "payablesUsd", "inventoryUsd", "unshippedUsd",
        "headcount", "annualisedPayUsd", "ledgerPayrollUsd", "creditHold", "changed", "action", "target",
        "status", "from", "to", "rows", "buckets", "accounts", "categories", "items", "value", "before", "after",
    };

    public static (string Evidence, string Metrics) Extract(JsonElement root) =>
        ManufacturingActivityEvidence.Extract(root, SafeResponseTools, SafeFields);
}
