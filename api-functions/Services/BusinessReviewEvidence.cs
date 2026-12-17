using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace api_functions.Services;

/// <summary>
/// Aggregate review evidence. A zero observation count means no coverage, not a measured zero.
/// Freight, estimated overtime premium and standard scrap value are not a gross-margin calculation.
/// </summary>
public sealed class BusinessReviewEvidence(IConfiguration config)
{
    public async Task<Dictionary<string, decimal>> ReadAsync(
        string department, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var query = BuildQuery(department, from, to, ct);
        await using var connection = new SqlConnection(config["SQL_CONNECTION_STRING"]
            ?? throw new InvalidOperationException("SQL_CONNECTION_STRING is not configured."));
        IDictionary<string, object> row = await connection.QuerySingleAsync(query);
        return row.ToDictionary(pair => pair.Key, pair => Convert.ToDecimal(pair.Value), StringComparer.Ordinal);
    }

    internal static CommandDefinition BuildQuery(string department, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (from.Year < 1753 || from > to || to == DateOnly.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(from), "Invalid SQL reporting window.");

        var sql = department switch
        {
            "Finance" => Finance,
            "People" => People,
            "Manufacturing" => Manufacturing,
            _ => throw new ArgumentException("Unknown review department.", nameof(department))
        };
        var parameters = new
        {
            From = from.ToDateTime(TimeOnly.MinValue),
            Until = to.AddDays(1).ToDateTime(TimeOnly.MinValue),
            Premium = PayrollCalculator.OvertimePremiumFactor
        };
        return new CommandDefinition(sql, parameters, cancellationToken: ct);
    }

    // Aggregate separately: a join of order headers would multiply both amounts.
    private const string Finance = """
        SELECT s.salesOrders, s.revenueUsd, p.purchaseOrders, p.purchaseFreightCostUsd, c.cashEntries, c.netCashFlowUsd
        FROM (
            SELECT COUNT_BIG(*) AS salesOrders, CONVERT(decimal(19, 2), COALESCE(SUM(SubTotal), 0)) AS revenueUsd
            FROM Sales.SalesOrderHeader
            WHERE OrderDate >= @From AND OrderDate < @Until AND Status NOT IN (4, 6)
        ) s
        CROSS JOIN (
            SELECT COUNT_BIG(*) AS purchaseOrders, CONVERT(decimal(19, 2), COALESCE(SUM(Freight), 0)) AS purchaseFreightCostUsd
            FROM Purchasing.PurchaseOrderHeader
            WHERE OrderDate >= @From AND OrderDate < @Until AND Status <> 3
        ) p
        CROSS JOIN (
            SELECT COUNT_BIG(*) AS cashEntries, CONVERT(decimal(19, 2), COALESCE(SUM(AmountUsd), 0)) AS netCashFlowUsd
            FROM Finance.CashLedger
            WHERE OccurredAt >= @From AND OccurredAt < @Until AND Category <> 'Opening'
        ) c;
        """;

    // Value only the incremental premium, never base wages or operation costs.
    // Do not substitute a future rate when pay history doesn't cover a work date.
    private const string People = """
        SELECT (SELECT COUNT_BIG(*) FROM People.RosterAssignment
                WHERE WorkDate >= @From AND WorkDate < @Until AND Status = 'Published') AS publishedAssignments,
               CASE WHEN COUNT(DISTINCT t.BusinessEntityID) >= 5 THEN COUNT_BIG(*) ELSE 0 END AS hourlyTimecards,
               CASE WHEN COUNT(DISTINCT t.BusinessEntityID) >= 5 THEN SUM(t.OvertimeHours) ELSE 0 END AS overtimeHours,
               CONVERT(decimal(19, 2), CASE WHEN COUNT(DISTINCT t.BusinessEntityID) >= 5
                   THEN COALESCE(SUM(t.OvertimeHours * pay.Rate * @Premium), 0) ELSE 0 END) AS overtimePremiumCostUsd,
               CASE WHEN COUNT(DISTINCT t.BusinessEntityID) >= 5 THEN
                   SUM(CASE WHEN pay.Rate IS NULL THEN t.OvertimeHours ELSE 0 END) ELSE 0 END AS unpricedOvertimeHours
        FROM People.Timecard t
        JOIN HumanResources.Employee e ON e.BusinessEntityID = t.BusinessEntityID
        OUTER APPLY (
            SELECT TOP (1) h.Rate
            FROM HumanResources.EmployeePayHistory h
            WHERE h.BusinessEntityID = t.BusinessEntityID AND h.RateChangeDate < DATEADD(day, 1, t.WorkDate)
            ORDER BY h.RateChangeDate DESC
        ) pay
        WHERE t.WorkDate >= @From AND t.WorkDate < @Until
          AND t.Status IN ('Approved', 'Corrected') AND e.SalariedFlag = 0;
        """;

    // Use the product standard, not actual routing costs that can include overtime.
    private const string Manufacturing = """
        SELECT COUNT_BIG(*) AS completedWorkOrders,
               COUNT_BIG(CASE WHEN w.EndDate > w.DueDate THEN 1 END) AS lateWorkOrders,
               (SELECT COALESCE(SUM(DemandHours), 0) FROM People.vStaffingDemand
                WHERE WorkDate >= @From AND WorkDate < @Until) AS demandHours,
               (SELECT COALESCE(SUM(CONVERT(bigint, Quantity)), 0) FROM Production.ProductInventory) AS currentInventoryUnits,
               COALESCE(SUM(CONVERT(bigint, w.StockedQty)), 0) AS stockedUnits,
               COALESCE(SUM(CONVERT(bigint, w.ScrappedQty)), 0) AS scrappedUnits,
               CONVERT(decimal(19, 2), COALESCE(SUM(w.ScrappedQty * p.StandardCost), 0)) AS scrapCostUsd
        FROM Production.WorkOrder w
        JOIN Production.Product p ON p.ProductID = w.ProductID
        WHERE w.EndDate >= @From AND w.EndDate < @Until;
        """;
}
