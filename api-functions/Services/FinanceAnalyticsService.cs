using Dapper;
using Microsoft.Data.SqlClient;

namespace api_functions.Services;

public record AnalyticsPeriod(DateTime From, DateTime To);

public record ProductMarginRow(
    int ProductId,
    string Name,
    string? CategoryName,
    string? SubcategoryName,
    decimal ListPrice,
    decimal StandardCost,
    decimal? ListMarginPct,
    int Units,
    decimal RevenueUsd,
    decimal CostUsd,
    decimal GrossProfitUsd,
    decimal? GrossMarginPct,
    decimal DiscountUsd,
    bool Discontinued);

public record ProductMargins(
    AnalyticsPeriod Period,
    string Sort,
    decimal TotalRevenueUsd,
    decimal TotalCostUsd,
    decimal TotalGrossProfitUsd,
    int NegativeMarginProducts,
    int BelowCostListPrices,
    IReadOnlyList<ProductMarginRow> Rows);

public record PromotionRow(
    int SpecialOfferId,
    string Description,
    string? Category,
    string? Type,
    decimal DiscountPct,
    DateTime StartDate,
    DateTime EndDate,
    bool IsActive,
    int ProductCount,
    int OrderLines,
    int Units,
    decimal GrossUsd,
    decimal DiscountUsd,
    decimal NetRevenueUsd,
    decimal CostUsd,
    decimal GrossProfitUsd);

public record PromotionPerformance(
    AnalyticsPeriod Period,
    decimal TotalDiscountUsd,
    decimal TotalNetRevenueUsd,
    int ActivePromotions,
    IReadOnlyList<PromotionRow> Rows);

public record ShipMethodRow(
    int ShipMethodId,
    string Name,
    decimal ShipBase,
    decimal ShipRate,
    int SalesOrders,
    decimal SalesFreightUsd,
    int PurchaseOrders,
    decimal PurchaseFreightUsd);

public record ShipMethodCosts(
    AnalyticsPeriod Period,
    decimal SalesFreightUsd,
    decimal PurchaseFreightUsd,
    IReadOnlyList<ShipMethodRow> Rows);

public record StoreProfitRow(
    int StoreId,
    string StoreName,
    string? TerritoryName,
    int Orders,
    decimal RevenueUsd,
    decimal CostUsd,
    decimal GrossProfitUsd,
    int UnshippedOrders,
    decimal UnshippedValueUsd,
    int? OldestUnshippedDays,
    bool CreditHold,
    string? HoldReason);

public record StoreProfitability(
    AnalyticsPeriod Period,
    string Sort,
    int StoresWithOrders,
    int StoresOnHold,
    decimal TotalRevenueUsd,
    decimal TotalUnshippedValueUsd,
    IReadOnlyList<StoreProfitRow> Rows);

public record PayrollDepartmentRow(
    string Department,
    string? GroupName,
    int Headcount,
    decimal AnnualisedPayUsd,
    decimal AvgHourlyRate,
    int PayChangesInPeriod,
    decimal LedgerPayrollUsd);

public record PayrollSummary(
    AnalyticsPeriod Period,
    int Headcount,
    decimal AnnualisedPayUsd,
    decimal LedgerPayrollUsd,
    int PayChangesInPeriod,
    IReadOnlyList<PayrollDepartmentRow> Departments);

/// <summary>
/// Read-only profitability analytics for the Finance Manager and the AI Finance Manager.
/// Explains why cash moves (margins, promotions, freight, B2B stores, payroll) rather than
/// only where it moved. Every query is fixed SQL text with bound parameters; payroll is
/// aggregated by department and never returns employee names or individual rates.
/// </summary>
public class FinanceAnalyticsService
{
    public const int MaxRows = 100;
    public const decimal HoursPerYear = 2080m;

    public static readonly IReadOnlyList<string> MarginSorts = ["gross-profit", "revenue", "margin", "list-margin"];
    public static readonly IReadOnlyList<string> StoreSorts = ["gross-profit", "revenue", "unshipped"];

    // Rejected (4) and Cancelled (6) orders never produce revenue.
    private const string RevenueStatuses = "h.Status NOT IN (4, 6)";

    private readonly string _connectionString;

    public FinanceAnalyticsService(string connectionString)
    {
        _connectionString = connectionString;
    }

    internal static int ClampTop(int? top) => Math.Clamp(top ?? 25, 1, MaxRows);

    /// <summary>
    /// Defaults the window to the simulated period that the cash ledger covers, so analytics
    /// line up with the cash figures instead of mixing in the historical OOB sales.
    /// </summary>
    private static async Task<AnalyticsPeriod> ResolvePeriodAsync(SqlConnection conn, DateTime? from, DateTime? to)
    {
        var end = to ?? DateTime.UtcNow;
        var start = from ?? await conn.ExecuteScalarAsync<DateTime?>(
            "SELECT MIN(OccurredAt) FROM Finance.CashLedger WHERE Category <> 'Opening'") ?? end.AddDays(-30);
        if (start >= end) start = end.AddHours(-1);
        return new AnalyticsPeriod(AsUtc(start), AsUtc(end));
    }

    // SQL datetime2 values are UTC but read back as Unspecified; tag them so JSON carries "Z".
    internal static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc   => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _                  => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    public async Task<ProductMargins> GetProductMarginsAsync(DateTime? from, DateTime? to, string? sort, int? top, int? productCategoryId)
    {
        sort = string.IsNullOrEmpty(sort) ? "gross-profit" : sort;
        var orderBy = sort switch
        {
            "revenue" => "RevenueUsd DESC",
            "margin" => "CASE WHEN RevenueUsd = 0 THEN 1 ELSE 0 END, GrossProfitUsd / NULLIF(RevenueUsd, 0)",
            "list-margin" => "(ListPrice - StandardCost) / NULLIF(ListPrice, 0)",
            _ => "GrossProfitUsd",
        };

        await using var conn = new SqlConnection(_connectionString);
        var period = await ResolvePeriodAsync(conn, from, to);
        var args = new { period.From, period.To, Top = ClampTop(top), CategoryId = productCategoryId };
        using var grid = await conn.QueryMultipleAsync($"""
            WITH Sold AS (
                SELECT d.ProductID,
                       SUM(d.OrderQty) AS Units,
                       SUM(d.LineTotal) AS RevenueUsd,
                       SUM(d.OrderQty * d.UnitPrice * d.UnitPriceDiscount) AS DiscountUsd
                FROM Sales.SalesOrderDetail d
                INNER JOIN Sales.SalesOrderHeader h ON h.SalesOrderID = d.SalesOrderID
                WHERE h.OrderDate >= @From AND h.OrderDate < @To AND {RevenueStatuses}
                GROUP BY d.ProductID
            ), Margins AS (
                SELECT p.ProductID AS ProductId, p.Name, pc.Name AS CategoryName, ps.Name AS SubcategoryName,
                       p.ListPrice, p.StandardCost,
                       CONVERT(decimal(9, 4), CASE WHEN p.ListPrice > 0 THEN (p.ListPrice - p.StandardCost) / p.ListPrice END) AS ListMarginPct,
                       ISNULL(s.Units, 0) AS Units,
                       CONVERT(decimal(19, 2), ISNULL(s.RevenueUsd, 0)) AS RevenueUsd,
                       CONVERT(decimal(19, 2), ISNULL(s.Units, 0) * p.StandardCost) AS CostUsd,
                       CONVERT(decimal(19, 2), ISNULL(s.RevenueUsd, 0) - ISNULL(s.Units, 0) * p.StandardCost) AS GrossProfitUsd,
                       CONVERT(decimal(19, 2), ISNULL(s.DiscountUsd, 0)) AS DiscountUsd,
                       CONVERT(bit, CASE WHEN p.DiscontinuedDate IS NULL THEN 0 ELSE 1 END) AS Discontinued
                FROM Production.Product p
                LEFT JOIN Sold s ON s.ProductID = p.ProductID
                LEFT JOIN Production.ProductSubcategory ps ON ps.ProductSubcategoryID = p.ProductSubcategoryID AND RTRIM(ps.CultureID) = 'en'
                LEFT JOIN Production.ProductCategory pc ON pc.ProductCategoryID = ps.ProductCategoryID AND RTRIM(pc.CultureID) = 'en'
                WHERE p.FinishedGoodsFlag = 1 AND p.ListPrice > 0
                  AND (@CategoryId IS NULL OR ps.ProductCategoryID = @CategoryId)
                  AND (s.ProductID IS NOT NULL OR p.ListPrice < p.StandardCost)
            )
            SELECT * INTO #Margins FROM Margins;

            SELECT TOP (@Top) ProductId, Name, CategoryName, SubcategoryName, ListPrice, StandardCost, ListMarginPct,
                   Units, RevenueUsd, CostUsd, GrossProfitUsd,
                   CONVERT(decimal(9, 4), GrossProfitUsd / NULLIF(RevenueUsd, 0)) AS GrossMarginPct,
                   DiscountUsd, Discontinued
            FROM #Margins
            ORDER BY {orderBy}, ProductId;

            SELECT ISNULL(SUM(RevenueUsd), 0) AS RevenueUsd, ISNULL(SUM(CostUsd), 0) AS CostUsd,
                   ISNULL(SUM(GrossProfitUsd), 0) AS GrossProfitUsd,
                   COUNT(CASE WHEN GrossProfitUsd < 0 THEN 1 END) AS NegativeMargin,
                   COUNT(CASE WHEN ListPrice < StandardCost THEN 1 END) AS BelowCost
            FROM #Margins;
            """, args);
        var rows = (await grid.ReadAsync<ProductMarginRow>()).ToList();
        var totals = await grid.ReadSingleAsync<(decimal RevenueUsd, decimal CostUsd, decimal GrossProfitUsd, int NegativeMargin, int BelowCost)>();
        return new ProductMargins(period, sort, totals.RevenueUsd, totals.CostUsd, totals.GrossProfitUsd,
            totals.NegativeMargin, totals.BelowCost, rows);
    }

    public async Task<PromotionPerformance> GetPromotionPerformanceAsync(DateTime? from, DateTime? to, int? top)
    {
        await using var conn = new SqlConnection(_connectionString);
        var period = await ResolvePeriodAsync(conn, from, to);
        var args = new { period.From, period.To, Top = ClampTop(top) };
        var rows = (await conn.QueryAsync<PromotionRow>($"""
            WITH Offers AS (
                SELECT DISTINCT SpecialOfferID FROM Sales.SpecialOffer WHERE SpecialOfferID <> 1
            ), Sold AS (
                SELECT d.SpecialOfferID,
                       COUNT(*) AS OrderLines,
                       SUM(d.OrderQty) AS Units,
                       SUM(d.OrderQty * d.UnitPrice) AS GrossUsd,
                       SUM(d.OrderQty * d.UnitPrice * d.UnitPriceDiscount) AS DiscountUsd,
                       SUM(d.LineTotal) AS NetRevenueUsd,
                       SUM(d.OrderQty * p.StandardCost) AS CostUsd
                FROM Sales.SalesOrderDetail d
                INNER JOIN Sales.SalesOrderHeader h ON h.SalesOrderID = d.SalesOrderID
                INNER JOIN Production.Product p ON p.ProductID = d.ProductID
                WHERE h.OrderDate >= @From AND h.OrderDate < @To AND {RevenueStatuses} AND d.SpecialOfferID <> 1
                GROUP BY d.SpecialOfferID
            )
            SELECT TOP (@Top)
                   o.SpecialOfferID AS SpecialOfferId, so.Description, so.Category, so.Type,
                   CONVERT(decimal(9, 4), so.DiscountPct) AS DiscountPct, so.StartDate, so.EndDate,
                   CONVERT(bit, CASE WHEN so.StartDate <= SYSUTCDATETIME() AND so.EndDate >= SYSUTCDATETIME() THEN 1 ELSE 0 END) AS IsActive,
                   (SELECT COUNT(*) FROM Sales.SpecialOfferProduct sop WHERE sop.SpecialOfferID = o.SpecialOfferID) AS ProductCount,
                   ISNULL(s.OrderLines, 0) AS OrderLines, ISNULL(s.Units, 0) AS Units,
                   CONVERT(decimal(19, 2), ISNULL(s.GrossUsd, 0)) AS GrossUsd,
                   CONVERT(decimal(19, 2), ISNULL(s.DiscountUsd, 0)) AS DiscountUsd,
                   CONVERT(decimal(19, 2), ISNULL(s.NetRevenueUsd, 0)) AS NetRevenueUsd,
                   CONVERT(decimal(19, 2), ISNULL(s.CostUsd, 0)) AS CostUsd,
                   CONVERT(decimal(19, 2), ISNULL(s.NetRevenueUsd, 0) - ISNULL(s.CostUsd, 0)) AS GrossProfitUsd
            FROM Offers o
            CROSS APPLY (
                SELECT TOP (1) x.Description, x.Category, x.Type, x.DiscountPct, x.StartDate, x.EndDate
                FROM Sales.SpecialOffer x
                WHERE x.SpecialOfferID = o.SpecialOfferID
                ORDER BY CASE WHEN RTRIM(x.CultureID) = 'en' THEN 0 ELSE 1 END, x.CultureID
            ) so
            LEFT JOIN Sold s ON s.SpecialOfferID = o.SpecialOfferID
            WHERE s.SpecialOfferID IS NOT NULL
               OR (so.StartDate <= SYSUTCDATETIME() AND so.EndDate >= SYSUTCDATETIME())
            ORDER BY ISNULL(s.DiscountUsd, 0) DESC, o.SpecialOfferID;
            """, args)).ToList();
        return new PromotionPerformance(period, rows.Sum(r => r.DiscountUsd), rows.Sum(r => r.NetRevenueUsd),
            rows.Count(r => r.IsActive), rows);
    }

    public async Task<ShipMethodCosts> GetShipMethodCostsAsync(DateTime? from, DateTime? to)
    {
        await using var conn = new SqlConnection(_connectionString);
        var period = await ResolvePeriodAsync(conn, from, to);
        var rows = (await conn.QueryAsync<ShipMethodRow>($"""
            SELECT sm.ShipMethodID AS ShipMethodId, sm.Name, sm.ShipBase, sm.ShipRate,
                   ISNULL(so.Orders, 0) AS SalesOrders, CONVERT(decimal(19, 2), ISNULL(so.Freight, 0)) AS SalesFreightUsd,
                   ISNULL(po.Orders, 0) AS PurchaseOrders, CONVERT(decimal(19, 2), ISNULL(po.Freight, 0)) AS PurchaseFreightUsd
            FROM Purchasing.ShipMethod sm
            OUTER APPLY (
                SELECT COUNT(*) AS Orders, SUM(h.Freight) AS Freight
                FROM Sales.SalesOrderHeader h
                WHERE h.ShipMethodID = sm.ShipMethodID AND h.OrderDate >= @From AND h.OrderDate < @To AND {RevenueStatuses}
            ) so
            OUTER APPLY (
                SELECT COUNT(*) AS Orders, SUM(p.Freight) AS Freight
                FROM Purchasing.PurchaseOrderHeader p
                WHERE p.ShipMethodID = sm.ShipMethodID AND p.OrderDate >= @From AND p.OrderDate < @To AND p.Status <> 3
            ) po
            ORDER BY ISNULL(po.Freight, 0) + ISNULL(so.Freight, 0) DESC, sm.ShipMethodID;
            """, new { period.From, period.To })).ToList();
        return new ShipMethodCosts(period, rows.Sum(r => r.SalesFreightUsd), rows.Sum(r => r.PurchaseFreightUsd), rows);
    }

    public async Task<StoreProfitability> GetStoreProfitabilityAsync(DateTime? from, DateTime? to, string? sort, int? top)
    {
        sort = string.IsNullOrEmpty(sort) ? "gross-profit" : sort;
        var orderBy = sort switch
        {
            "revenue" => "RevenueUsd DESC",
            "unshipped" => "UnshippedValueUsd DESC",
            _ => "GrossProfitUsd",
        };

        await using var conn = new SqlConnection(_connectionString);
        var period = await ResolvePeriodAsync(conn, from, to);
        var args = new { period.From, period.To, Top = ClampTop(top) };
        using var grid = await conn.QueryMultipleAsync($"""
            WITH StoreOrders AS (
                SELECT c.StoreID, h.SalesOrderID, h.OrderDate, h.Status, h.SubTotal,
                       (SELECT SUM(d.OrderQty * p.StandardCost)
                        FROM Sales.SalesOrderDetail d
                        INNER JOIN Production.Product p ON p.ProductID = d.ProductID
                        WHERE d.SalesOrderID = h.SalesOrderID) AS CostUsd
                FROM Sales.SalesOrderHeader h
                INNER JOIN Sales.Customer c ON c.CustomerID = h.CustomerID
                WHERE c.StoreID IS NOT NULL AND {RevenueStatuses}
                  AND ((h.OrderDate >= @From AND h.OrderDate < @To) OR h.Status IN (1, 2, 3))
            ), Totals AS (
                SELECT s.BusinessEntityID AS StoreId, s.Name AS StoreName, t.Name AS TerritoryName,
                       COUNT(CASE WHEN o.OrderDate >= @From AND o.OrderDate < @To THEN 1 END) AS Orders,
                       CONVERT(decimal(19, 2), ISNULL(SUM(CASE WHEN o.OrderDate >= @From AND o.OrderDate < @To THEN o.SubTotal END), 0)) AS RevenueUsd,
                       CONVERT(decimal(19, 2), ISNULL(SUM(CASE WHEN o.OrderDate >= @From AND o.OrderDate < @To THEN o.CostUsd END), 0)) AS CostUsd,
                       COUNT(CASE WHEN o.Status IN (1, 2, 3) THEN 1 END) AS UnshippedOrders,
                       CONVERT(decimal(19, 2), ISNULL(SUM(CASE WHEN o.Status IN (1, 2, 3) THEN o.SubTotal END), 0)) AS UnshippedValueUsd,
                       DATEDIFF(day, MIN(CASE WHEN o.Status IN (1, 2, 3) THEN o.OrderDate END), SYSUTCDATETIME()) AS OldestUnshippedDays,
                       CONVERT(bit, ISNULL(MAX(CONVERT(int, sas.CreditHold)), 0)) AS CreditHold,
                       MAX(CASE WHEN sas.CreditHold = 1 THEN sas.Reason END) AS HoldReason
                FROM Sales.Store s
                LEFT JOIN StoreOrders o ON o.StoreID = s.BusinessEntityID
                LEFT JOIN Finance.StoreAccountStatus sas ON sas.StoreID = s.BusinessEntityID
                OUTER APPLY (
                    SELECT TOP (1) c.TerritoryID FROM Sales.Customer c
                    WHERE c.StoreID = s.BusinessEntityID ORDER BY c.CustomerID
                ) c
                LEFT JOIN Sales.SalesTerritory t ON t.TerritoryID = c.TerritoryID
                GROUP BY s.BusinessEntityID, s.Name, t.Name
                HAVING COUNT(o.SalesOrderID) > 0 OR MAX(CONVERT(int, sas.CreditHold)) = 1
            )
            SELECT * INTO #Totals FROM Totals;

            SELECT TOP (@Top) StoreId, StoreName, TerritoryName, Orders, RevenueUsd, CostUsd,
                   CONVERT(decimal(19, 2), RevenueUsd - CostUsd) AS GrossProfitUsd,
                   UnshippedOrders, UnshippedValueUsd, OldestUnshippedDays, CreditHold, HoldReason
            FROM #Totals
            ORDER BY {orderBy}, StoreId;

            SELECT COUNT(CASE WHEN Orders > 0 THEN 1 END) AS StoresWithOrders,
                   COUNT(CASE WHEN CreditHold = 1 THEN 1 END) AS StoresOnHold,
                   ISNULL(SUM(RevenueUsd), 0) AS RevenueUsd,
                   ISNULL(SUM(UnshippedValueUsd), 0) AS UnshippedUsd
            FROM #Totals;
            """, args);
        var rows = (await grid.ReadAsync<StoreProfitRow>()).ToList();
        var totals = await grid.ReadSingleAsync<(int StoresWithOrders, int StoresOnHold, decimal RevenueUsd, decimal UnshippedUsd)>();
        return new StoreProfitability(period, sort, totals.StoresWithOrders, totals.StoresOnHold,
            totals.RevenueUsd, totals.UnshippedUsd, rows);
    }

    public async Task<PayrollSummary> GetPayrollSummaryAsync(DateTime? from, DateTime? to)
    {
        await using var conn = new SqlConnection(_connectionString);
        var period = await ResolvePeriodAsync(conn, from, to);
        var rows = (await conn.QueryAsync<PayrollDepartmentRow>("""
            WITH CurrentDept AS (
                SELECT edh.BusinessEntityID, edh.DepartmentID
                FROM HumanResources.EmployeeDepartmentHistory edh
                INNER JOIN HumanResources.Employee e ON e.BusinessEntityID = edh.BusinessEntityID
                WHERE edh.EndDate IS NULL AND e.CurrentFlag = 1
            ), CurrentRate AS (
                SELECT ph.BusinessEntityID, ph.Rate,
                       ROW_NUMBER() OVER (PARTITION BY ph.BusinessEntityID ORDER BY ph.RateChangeDate DESC) AS rn
                FROM HumanResources.EmployeePayHistory ph
            ), Staff AS (
                SELECT d.Name AS Department, d.GroupName,
                       COUNT(DISTINCT cd.BusinessEntityID) AS Headcount,
                       SUM(cr.Rate) AS HourlyTotal,
                       AVG(cr.Rate) AS AvgHourlyRate
                FROM CurrentDept cd
                INNER JOIN HumanResources.Department d ON d.DepartmentID = cd.DepartmentID
                LEFT JOIN CurrentRate cr ON cr.BusinessEntityID = cd.BusinessEntityID AND cr.rn = 1
                GROUP BY d.Name, d.GroupName
            ), Changes AS (
                SELECT d.Name AS Department, COUNT(*) AS PayChanges
                FROM HumanResources.EmployeePayHistory ph
                INNER JOIN CurrentDept cd ON cd.BusinessEntityID = ph.BusinessEntityID
                INNER JOIN HumanResources.Department d ON d.DepartmentID = cd.DepartmentID
                WHERE ph.RateChangeDate >= @From AND ph.RateChangeDate < @To
                GROUP BY d.Name
            ), Ledger AS (
                SELECT DepartmentName AS Department, -SUM(AmountUsd) AS PayrollUsd
                FROM Finance.vCashLedgerDetail
                WHERE Category = 'Payroll' AND OccurredAt >= @From AND OccurredAt < @To
                GROUP BY DepartmentName
            )
            SELECT COALESCE(s.Department, l.Department, 'Unassigned') AS Department, s.GroupName,
                   ISNULL(s.Headcount, 0) AS Headcount,
                   CONVERT(decimal(19, 2), ISNULL(s.HourlyTotal, 0) * @HoursPerYear) AS AnnualisedPayUsd,
                   CONVERT(decimal(19, 2), ISNULL(s.AvgHourlyRate, 0)) AS AvgHourlyRate,
                   ISNULL(c.PayChanges, 0) AS PayChangesInPeriod,
                   CONVERT(decimal(19, 2), ISNULL(l.PayrollUsd, 0)) AS LedgerPayrollUsd
            FROM Staff s
            FULL OUTER JOIN Ledger l ON l.Department = s.Department
            LEFT JOIN Changes c ON c.Department = COALESCE(s.Department, l.Department)
            ORDER BY ISNULL(l.PayrollUsd, 0) DESC, ISNULL(s.HourlyTotal, 0) DESC;
            """, new { period.From, period.To, HoursPerYear })).ToList();
        return new PayrollSummary(period, rows.Sum(r => r.Headcount), rows.Sum(r => r.AnnualisedPayUsd),
            rows.Sum(r => r.LedgerPayrollUsd), rows.Sum(r => r.PayChangesInPeriod), rows);
    }
}
