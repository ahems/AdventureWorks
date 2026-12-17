using System.ComponentModel;
using AdventureWorks.Services;
using ModelContextProtocol.Server;

namespace AdventureWorks.Tools;

/// <summary>
/// MCP tools over the company cash ledger (Finance SQL schema). Every simulator cash movement is
/// categorised and attributed (vendor, product, employee, location, territory, store, channel),
/// so these tools let a finance user or agent explain where cash came from and went.
/// Analytics tools find root causes; action tools (finance.write) change list prices, discontinue
/// products, adjust promotions and set store credit holds through the audited Functions path.
/// </summary>
[McpServerToolType]
public class FinanceMcpTools
{
    private readonly FinanceService _finance;

    public FinanceMcpTools(FinanceService finance) => _finance = finance;

    [McpServerTool]
    [Description("Get the company cash position: per-currency balances with USD equivalents, the opening balance, total inflows and outflows since opening, and net cash movement per category (Revenue, Procurement, ProcurementRefund, ManufacturingOverhead, Payroll, Scrap, WarehouseDamage, Adjustment). Start here when asked why cash is up or down or negative, then drill in: get_cash_flow (when it turned), get_cash_breakdown (who/what), get_product_margins (below-cost prices, loss-making products), get_promotion_performance (discounts), get_ship_method_costs (freight), get_store_profitability (unprofitable or unshipped B2B stores) and get_payroll_summary (payroll by department).")]
    public Task<string> get_finance_overview() => _finance.GetOverviewAsync();

    [McpServerTool]
    [Description("Get cash flow over time in hour, day or week buckets. Each bucket has inflow, outflow, net, closing balance (USD) and net per category. Use to find when cash turned negative and which category drove it.")]
    public Task<string> get_cash_flow(
        [Description("Optional ISO 8601 start (UTC). Defaults to the first simulator activity.")] string? from = null,
        [Description("Optional ISO 8601 end (UTC). Defaults to now.")] string? to = null,
        [Description("Bucket size: 'auto' (default), 'hour', 'day' or 'week'.")] string? bucket = null)
        => _finance.GetCashFlowAsync(from, to, bucket);

    [McpServerTool]
    [Description("Break cash inflows or outflows down by a dimension, largest first, with each row's USD amount, entry count and share. Dimensions: category, sourceType, vendor, product, productCategory, productSubcategory, employee, department, location, territory, territoryGroup, store, channel, currency.")]
    public Task<string> get_cash_breakdown(
        [Description("Dimension to group by, e.g. 'vendor' or 'productCategory'.")] string dimension,
        [Description("'out' for spend (default) or 'in' for receipts.")] string direction = "out",
        [Description("Optional category filter, e.g. 'Procurement' or 'Payroll'.")] string? category = null,
        [Description("Optional ISO 8601 start (UTC).")] string? from = null,
        [Description("Optional ISO 8601 end (UTC).")] string? to = null,
        [Description("Number of rows (1-100). Default 10; the remainder is summarised as Other.")] int top = 10)
        => _finance.GetBreakdownAsync(dimension, direction, category, from, to, top);

    [McpServerTool]
    [Description("Get working-capital indicators: cash, inventory value at standard cost (finished goods vs components), purchase orders already paid but not yet received, unshipped customer orders awaiting cash with aging, average hours from order to cash and from paying a supplier to receiving goods, and simulated revenue vs procurement totals.")]
    public Task<string> get_working_capital() => _finance.GetWorkingCapitalAsync();

    [McpServerTool]
    [Description("Search individual cash ledger entries (newest first) with vendor, product, employee, location and order attribution. Returns matching entries plus the total match count and USD sum.")]
    public Task<string> search_cash_ledger(
        [Description("Optional category filter.")] string? category = null,
        [Description("Optional 'in' or 'out'.")] string? direction = null,
        [Description("Optional vendor BusinessEntityID.")] int? vendorId = null,
        [Description("Optional ProductID.")] int? productId = null,
        [Description("Optional PurchaseOrderID.")] int? purchaseOrderId = null,
        [Description("Optional SalesOrderID.")] int? salesOrderId = null,
        [Description("Optional WorkOrderID.")] int? workOrderId = null,
        [Description("Optional text matched against description and reference.")] string? search = null,
        [Description("Entries to return (1-100). Default 20.")] int first = 20)
        => _finance.SearchLedgerAsync(category, direction, vendorId, productId, purchaseOrderId, salesOrderId, workOrderId, search, first);

    [McpServerTool]
    [Description("Rank finished-goods products by realised sales profitability for a period: units, revenue, cost at standard cost, gross profit, gross margin %, discounts given, plus each product's current ListPrice, StandardCost and list margin %. Summary counts flag products sold at a negative margin and products whose ListPrice is below StandardCost (every sale loses money). Use when cash is falling and revenue does not cover procurement/manufacturing: the default 'gross-profit' sort lists the biggest loss-makers first, and sort 'list-margin' surfaces below-cost list prices (negative listMarginPct) even before they sell. Check negativeMarginProducts/belowCostListPrices first. Candidates for change_product_list_price (below-cost or thin list margins) or discontinue_product (persistent losses).")]
    public Task<string> get_product_margins(
        [Description("Optional ISO 8601 start (UTC). Defaults to the start of simulated cash activity.")] string? from = null,
        [Description("Optional ISO 8601 end (UTC). Defaults to now.")] string? to = null,
        [Description("Sort: 'gross-profit' (default, lowest/most negative first), 'revenue', 'margin' (realised gross margin %, lowest first) or 'list-margin' (ListPrice vs StandardCost, lowest first).")] string? sort = null,
        [Description("Rows to return (1-100). Default 20.")] int top = 20,
        [Description("Optional ProductCategoryID filter (1 Bikes, 2 Components, 3 Clothing, 4 Accessories).")] int? productCategoryId = null)
        => _finance.GetProductMarginsAsync(from, to, sort, top, productCategoryId);

    [McpServerTool]
    [Description("Measure promotion (Sales.SpecialOffer) performance for a period: discount %, active window, products covered, order lines, units, gross sales, discount given away, net revenue, cost and gross profit per promotion, plus total discount and active promotion count. Use to find promotions whose discount pushes sales below cost or gives away more cash than they generate; fix with adjust_promotion (reduce the discount or end it now).")]
    public Task<string> get_promotion_performance(
        [Description("Optional ISO 8601 start (UTC).")] string? from = null,
        [Description("Optional ISO 8601 end (UTC).")] string? to = null,
        [Description("Rows to return (1-100). Default 20.")] int top = 20)
        => _finance.GetPromotionPerformanceAsync(from, to, top);

    [McpServerTool]
    [Description("Compare freight cost by ship method for a period: base and per-weight rate, number of sales orders and freight charged on them, number of purchase orders and freight paid to vendors. Use to tell whether inbound/outbound freight is a material cash drain. Changing ship methods is not an executable action; recommend it as advisory.")]
    public Task<string> get_ship_method_costs(
        [Description("Optional ISO 8601 start (UTC).")] string? from = null,
        [Description("Optional ISO 8601 end (UTC).")] string? to = null)
        => _finance.GetShipMethodCostsAsync(from, to);

    [McpServerTool]
    [Description("Rank B2B reseller stores for a period by orders, revenue, cost, gross profit, unshipped orders/value and age of the oldest unshipped order, with each store's current credit-hold status and reason. Use to find stores that are unprofitable or tie up working capital in unshipped orders awaiting cash. Placing a store on credit hold (set_store_credit_hold) stops new B2B orders from that store until released.")]
    public Task<string> get_store_profitability(
        [Description("Optional ISO 8601 start (UTC).")] string? from = null,
        [Description("Optional ISO 8601 end (UTC).")] string? to = null,
        [Description("Sort: 'gross-profit' (default, lowest first), 'revenue' or 'unshipped' (largest unshipped value first).")] string? sort = null,
        [Description("Rows to return (1-100). Default 20.")] int top = 20)
        => _finance.GetStoreProfitabilityAsync(from, to, sort, top);

    [McpServerTool]
    [Description("Summarise payroll by department for a period: headcount, annualised pay, average hourly rate, pay-rate changes in the period and Payroll cash actually paid from the ledger, with company totals. Use when Payroll is a large outflow category. Salary, hiring and headcount changes are never executable here: recommend them as advisory with handoff 'hr-agent'.")]
    public Task<string> get_payroll_summary(
        [Description("Optional ISO 8601 start (UTC).")] string? from = null,
        [Description("Optional ISO 8601 end (UTC).")] string? to = null)
        => _finance.GetPayrollSummaryAsync(from, to);

    [McpServerTool]
    [Description("Change a sellable finished good's ListPrice (finance.write). The new price must be > 0, have at most two decimals and be within 0.5x-2x of the current list price; a reason is mandatory and recorded in the audit trail. Use to fix list prices below or barely above StandardCost found with get_product_margins. Returns {action,target,changed,summary,before,after}. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> change_product_list_price(
        [Description("ProductID of the finished good.")] int productId,
        [Description("New list price in USD (two decimals max, 0.5x-2x current).")] decimal newListPrice,
        [Description("Mandatory business justification with the evidence (max 400 characters).")] string reason)
        => _finance.ChangeListPriceAsync(productId, newListPrice, reason);

    [McpServerTool]
    [Description("Discontinue a finished good so it is no longer sold or built (finance.write). Idempotent: an already discontinued product returns changed=false. A reason is mandatory. Use only for products that persistently lose money where a price change is not enough. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> discontinue_product(
        [Description("ProductID of the finished good.")] int productId,
        [Description("Mandatory business justification with the evidence (max 400 characters).")] string reason)
        => _finance.DiscontinueProductAsync(productId, reason);

    [McpServerTool]
    [Description("Reduce or end a promotion (Sales.SpecialOffer) (finance.write). Specify exactly one of newDiscountPct (a fraction > 0 and <= 0.5, e.g. 0.10 for 10%) or endNow=true (ends the offer immediately). SpecialOfferID 1 ('No Discount') cannot be changed. A reason is mandatory. Use for promotions that get_promotion_performance shows are unprofitable. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> adjust_promotion(
        [Description("SpecialOfferID of the promotion.")] int specialOfferId,
        [Description("Mandatory business justification with the evidence (max 400 characters).")] string reason,
        [Description("New discount as a fraction (0 < pct <= 0.5). Omit when endNow is true.")] decimal? newDiscountPct = null,
        [Description("True to end the promotion now instead of changing its discount.")] bool endNow = false)
        => _finance.AdjustPromotionAsync(specialOfferId, newDiscountPct, endNow, reason);

    [McpServerTool]
    [Description("Place a B2B store on credit hold (creditHold=true) or release it (false) (finance.write). A store on hold receives no new B2B orders until released. A reason is mandatory. Use for stores that get_store_profitability shows are unprofitable or carry large, aged unshipped balances. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> set_store_credit_hold(
        [Description("Store BusinessEntityID.")] int storeId,
        [Description("True to place on hold, false to release.")] bool creditHold,
        [Description("Mandatory business justification with the evidence (max 400 characters).")] string reason)
        => _finance.SetStoreCreditHoldAsync(storeId, creditHold, reason);

    [McpServerTool]
    [Description("Record a manual cash adjustment (positive credit or negative debit) with a mandatory explanation. Requires finance.write. Use only when a user explicitly asks to correct the ledger.")]
    public Task<string> record_cash_adjustment(
        [Description("Signed amount in the account currency; non-zero, magnitude at most 10,000,000.")] decimal amount,
        [Description("Reason for the adjustment (max 300 characters).")] string description,
        [Description("ISO 4217 currency code. Defaults to USD.")] string currencyCode = "USD")
        => _finance.RecordAdjustmentAsync(currencyCode, amount, description);
}
