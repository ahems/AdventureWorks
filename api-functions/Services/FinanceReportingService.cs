using Dapper;
using Microsoft.Data.SqlClient;

namespace api_functions.Services;

public record CategoryTotal(string Category, decimal AmountUsd, int EntryCount);

public record FinanceOverview(
    IReadOnlyList<BankAccountBalance> Accounts,
    decimal TotalCashUsd,
    decimal OpeningCashUsd,
    decimal NetChangeUsd,
    decimal InflowUsd,
    decimal OutflowUsd,
    int EntryCount,
    DateTime? FirstActivityAt,
    DateTime? LastActivityAt,
    IReadOnlyList<CategoryTotal> Categories,
    DateTimeOffset ReportedAtUtc);

public record CashFlowBucket(
    DateTime BucketStart,
    decimal InflowUsd,
    decimal OutflowUsd,
    decimal NetUsd,
    decimal ClosingBalanceUsd,
    IReadOnlyDictionary<string, decimal> ByCategory);

public record CashFlowSeries(string Bucket, DateTime From, DateTime To, IReadOnlyList<CashFlowBucket> Buckets);

public record BreakdownRow(string? Key, string Label, decimal AmountUsd, int EntryCount, decimal Share);

public record Breakdown(
    string Dimension,
    string Direction,
    decimal TotalUsd,
    int TotalEntries,
    IReadOnlyList<BreakdownRow> Rows,
    BreakdownRow? Other);

public record AgingBucket(string Label, int OrderCount, decimal AmountUsd);

public record WorkingCapital(
    decimal CashUsd,
    decimal FinishedGoodsInventoryUsd,
    decimal ComponentInventoryUsd,
    int PaidPurchaseOrdersInTransit,
    decimal PaidPurchasesInTransitUsd,
    int UnshippedOrderCount,
    decimal UnshippedOrderValueUsd,
    IReadOnlyList<AgingBucket> UnshippedAging,
    double? AvgHoursOrderToCash,
    double? AvgHoursPaidBeforeReceipt,
    decimal SimulatedRevenueUsd,
    decimal SimulatedProcurementUsd);

public record LedgerEntry(
    long LedgerEntryId,
    string ReferenceId,
    DateTime OccurredAt,
    string CurrencyCode,
    decimal AmountLocal,
    decimal FxRateToUsd,
    decimal AmountUsd,
    decimal BalanceAfter,
    string Category,
    string TransactionType,
    string SourceType,
    string Description,
    string? Channel,
    int? VendorId,
    string? VendorName,
    int? ProductId,
    string? ProductName,
    int? ProductSubcategoryId,
    string? SubcategoryName,
    int? ProductCategoryId,
    string? CategoryName,
    int? SalesOrderId,
    int? PurchaseOrderId,
    int? WorkOrderId,
    int? StoreId,
    string? StoreName,
    int? TerritoryId,
    string? TerritoryName,
    string? TerritoryGroup,
    short? LocationId,
    string? LocationName,
    int? EmployeeId,
    string? EmployeeName,
    string? DepartmentName);

public record LedgerPage(IReadOnlyList<LedgerEntry> Items, long? NextCursor, int MatchCount, decimal MatchTotalUsd);

public record LedgerEntryDetail(LedgerEntry Entry, IReadOnlyList<LedgerEntry> Related);

/// <summary>Filters shared by the ledger explorer and breakdown drill-downs.</summary>
public sealed record LedgerFilter
{
    public string? Category { get; init; }
    public string? Direction { get; init; }
    public string? CurrencyCode { get; init; }
    public string? Channel { get; init; }
    public string? SourceType { get; init; }
    public string? Department { get; init; }
    public string? TerritoryGroup { get; init; }
    public int? VendorId { get; init; }
    public int? ProductId { get; init; }
    public int? ProductCategoryId { get; init; }
    public int? ProductSubcategoryId { get; init; }
    public int? EmployeeId { get; init; }
    public short? LocationId { get; init; }
    public int? TerritoryId { get; init; }
    public int? StoreId { get; init; }
    public int? SalesOrderId { get; init; }
    public int? PurchaseOrderId { get; init; }
    public int? WorkOrderId { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public string? Search { get; init; }
    public bool IncludeOpening { get; init; }
}

/// <summary>
/// Read-only cash analytics over <c>Finance.vCashLedgerDetail</c>. Every dimension and filter
/// maps to fixed SQL text; caller input is only ever bound as a parameter.
/// </summary>
public class FinanceReportingService
{
    private readonly string _connectionString;

    public FinanceReportingService(string connectionString)
    {
        _connectionString = connectionString;
    }

    public static readonly IReadOnlyDictionary<string, (string Key, string Label)> Dimensions =
        new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["category"] = ("Category", "Category"),
            ["sourceType"] = ("SourceType", "SourceType"),
            ["vendor"] = ("CAST(VendorID AS nvarchar(20))", "VendorName"),
            ["product"] = ("CAST(ProductID AS nvarchar(20))", "ProductName"),
            ["productCategory"] = ("CAST(ProductCategoryID AS nvarchar(20))", "CategoryName"),
            ["productSubcategory"] = ("CAST(ProductSubcategoryID AS nvarchar(20))", "SubcategoryName"),
            ["employee"] = ("CAST(EmployeeID AS nvarchar(20))", "EmployeeName"),
            ["department"] = ("DepartmentName", "DepartmentName"),
            ["location"] = ("CAST(LocationID AS nvarchar(20))", "LocationName"),
            ["territory"] = ("CAST(TerritoryID AS nvarchar(20))", "TerritoryName"),
            ["territoryGroup"] = ("TerritoryGroup", "TerritoryGroup"),
            ["store"] = ("CAST(StoreID AS nvarchar(20))", "StoreName"),
            ["channel"] = ("Channel", "Channel"),
            ["currency"] = ("RTRIM(CurrencyCode)", "RTRIM(CurrencyCode)"),
        };

    public async Task<FinanceOverview> GetOverviewAsync()
    {
        await using var conn = new SqlConnection(_connectionString);
        var accounts = (await conn.QueryAsync<BankAccountBalance>(BankService.AccountsSql)).ToList();
        using var grid = await conn.QueryMultipleAsync("""
            SELECT ISNULL(SUM(CASE WHEN Category = 'Opening' THEN AmountUsd END), 0) AS OpeningUsd,
                   ISNULL(SUM(CASE WHEN Category <> 'Opening' AND AmountUsd > 0 THEN AmountUsd END), 0) AS InflowUsd,
                   ISNULL(SUM(CASE WHEN Category <> 'Opening' AND AmountUsd < 0 THEN -AmountUsd END), 0) AS OutflowUsd,
                   COUNT_BIG(CASE WHEN Category <> 'Opening' THEN 1 END) AS EntryCount,
                   MIN(CASE WHEN Category <> 'Opening' THEN OccurredAt END) AS FirstActivityAt,
                   MAX(OccurredAt) AS LastActivityAt
            FROM Finance.CashLedger;
            SELECT Category, SUM(AmountUsd) AS AmountUsd, COUNT(*) AS EntryCount
            FROM Finance.CashLedger
            WHERE Category <> 'Opening'
            GROUP BY Category
            ORDER BY SUM(AmountUsd);
            """);
        var totals = await grid.ReadSingleAsync<(decimal OpeningUsd, decimal InflowUsd, decimal OutflowUsd, long EntryCount, DateTime? FirstActivityAt, DateTime? LastActivityAt)>();
        var categories = (await grid.ReadAsync<CategoryTotal>()).ToList();
        var totalCash = accounts.Sum(a => a.BalanceUsd);

        return new FinanceOverview(
            accounts, totalCash, totals.OpeningUsd, totalCash - totals.OpeningUsd,
            totals.InflowUsd, totals.OutflowUsd, (int)totals.EntryCount,
            totals.FirstActivityAt, totals.LastActivityAt, categories, DateTimeOffset.UtcNow);
    }

    public static string ResolveBucket(string? requested, DateTime from, DateTime to)
    {
        if (requested is "hour" or "day" or "week") return requested;
        var span = to - from;
        return span <= TimeSpan.FromHours(48) ? "hour" : span <= TimeSpan.FromDays(60) ? "day" : "week";
    }

    public async Task<CashFlowSeries> GetCashFlowAsync(DateTime? from, DateTime? to, string? bucket)
    {
        await using var conn = new SqlConnection(_connectionString);
        var bounds = await conn.QuerySingleAsync<(DateTime? First, DateTime? Last)>(
            "SELECT MIN(OccurredAt), MAX(OccurredAt) FROM Finance.CashLedger WHERE Category <> 'Opening'");
        var end = to ?? DateTime.UtcNow;
        var start = from ?? bounds.First ?? end.AddDays(-7);
        if (start >= end) start = end.AddHours(-1);
        var size = ResolveBucket(bucket, start, end);
        var bucketExpr = size switch
        {
            "hour" => "DATEADD(hour, DATEDIFF(hour, 0, OccurredAt), 0)",
            "day" => "CAST(CAST(OccurredAt AS date) AS datetime2(3))",
            _ => "DATEADD(week, DATEDIFF(week, 0, OccurredAt), 0)",
        };

        var opening = await conn.ExecuteScalarAsync<decimal>(
            "SELECT ISNULL(SUM(AmountUsd), 0) FROM Finance.CashLedger WHERE OccurredAt < @Start OR Category = 'Opening'",
            new { Start = start });
        var rows = await conn.QueryAsync<(DateTime BucketStart, string Category, decimal Inflow, decimal Outflow)>($"""
            SELECT TOP (5000) {bucketExpr} AS BucketStart, Category,
                   ISNULL(SUM(CASE WHEN AmountUsd > 0 THEN AmountUsd END), 0) AS Inflow,
                   ISNULL(SUM(CASE WHEN AmountUsd < 0 THEN -AmountUsd END), 0) AS Outflow
            FROM Finance.CashLedger
            WHERE OccurredAt >= @Start AND OccurredAt <= @End AND Category <> 'Opening'
            GROUP BY {bucketExpr}, Category
            ORDER BY BucketStart
            """, new { Start = start, End = end });

        var running = opening;
        var buckets = new List<CashFlowBucket>();
        foreach (var group in rows.GroupBy(r => r.BucketStart).OrderBy(g => g.Key))
        {
            var inflow = group.Sum(r => r.Inflow);
            var outflow = group.Sum(r => r.Outflow);
            running += inflow - outflow;
            buckets.Add(new CashFlowBucket(
                group.Key, inflow, outflow, inflow - outflow, running,
                group.ToDictionary(r => r.Category, r => r.Inflow - r.Outflow)));
        }
        return new CashFlowSeries(size, start, end, buckets);
    }

    private static readonly HashSet<string> ProductDimensions =
        new(StringComparer.OrdinalIgnoreCase) { "product", "productCategory", "productSubcategory" };

    /// <summary>
    /// Purchase-order and sales-order postings are recorded once per order, so they carry no
    /// product. For product slicing each such entry is split across its order lines in proportion
    /// to line value; entries that already name a product (or have no lines) pass through unsplit.
    /// The split rows keep every other column, so all ledger filters still apply after allocation.
    /// </summary>
    internal const string LineAllocatedLedgerSql = """
        (SELECT d.LedgerEntryID, d.ReferenceId, d.OccurredAt, d.CurrencyCode, d.Category, d.TransactionType,
                d.SourceType, d.Description, d.Channel, d.VendorID, d.VendorName,
                d.SalesOrderID, d.PurchaseOrderID, d.WorkOrderID, d.StoreID, d.StoreName,
                d.TerritoryID, d.TerritoryName, d.TerritoryGroup, d.LocationID, d.LocationName,
                d.EmployeeID, d.EmployeeName, d.DepartmentName,
                CASE WHEN a.ProductID IS NULL THEN d.ProductID ELSE a.ProductID END AS ProductID,
                CASE WHEN a.ProductID IS NULL THEN d.ProductName ELSE a.ProductName END AS ProductName,
                CASE WHEN a.ProductID IS NULL THEN d.ProductSubcategoryID ELSE a.ProductSubcategoryID END AS ProductSubcategoryID,
                CASE WHEN a.ProductID IS NULL THEN d.SubcategoryName ELSE a.SubcategoryName END AS SubcategoryName,
                CASE WHEN a.ProductID IS NULL THEN d.ProductCategoryID ELSE a.ProductCategoryID END AS ProductCategoryID,
                CASE WHEN a.ProductID IS NULL THEN d.CategoryName ELSE a.CategoryName END AS CategoryName,
                CONVERT(decimal(19, 4), d.AmountUsd * ISNULL(a.Share, 1)) AS AmountUsd
         FROM Finance.vCashLedgerDetail d
         OUTER APPLY (
             SELECT x.ProductID, p.Name AS ProductName,
                    -- Raw parts have no subcategory; give them a drillable bucket (ID 0).
                    ISNULL(psc.ProductSubcategoryID, 0) AS ProductSubcategoryID,
                    ISNULL(psc.Name, N'Unclassified parts') AS SubcategoryName,
                    ISNULL(pc.ProductCategoryID, 0) AS ProductCategoryID,
                    ISNULL(pc.Name, N'Unclassified parts') AS CategoryName,
                    ISNULL(x.LineTotal / NULLIF(SUM(x.LineTotal) OVER (), 0), 1.0 / COUNT(*) OVER ()) AS Share
             FROM (
                 SELECT pod.ProductID, SUM(pod.LineTotal) AS LineTotal
                 FROM Purchasing.PurchaseOrderDetail pod
                 WHERE d.ProductID IS NULL AND pod.PurchaseOrderID = d.PurchaseOrderID
                 GROUP BY pod.ProductID
                 UNION ALL
                 SELECT sod.ProductID, SUM(sod.LineTotal)
                 FROM Sales.SalesOrderDetail sod
                 WHERE d.ProductID IS NULL AND d.PurchaseOrderID IS NULL AND sod.SalesOrderID = d.SalesOrderID
                 GROUP BY sod.ProductID
             ) x
             JOIN Production.Product p ON p.ProductID = x.ProductID
             -- Subcategory/category rows exist once per CultureID; join only the English row.
             LEFT JOIN Production.ProductSubcategory psc
                    ON psc.ProductSubcategoryID = p.ProductSubcategoryID AND RTRIM(psc.CultureID) = 'en'
             LEFT JOIN Production.ProductCategory pc
                    ON pc.ProductCategoryID = psc.ProductCategoryID AND RTRIM(pc.CultureID) = 'en'
         ) a) AS src
        """;

    internal static bool NeedsLineAllocation(string dimension, LedgerFilter filter) =>
        ProductDimensions.Contains(dimension)
        || filter.ProductId != null || filter.ProductCategoryId != null || filter.ProductSubcategoryId != null;

    public async Task<Breakdown> GetBreakdownAsync(string dimension, string direction, LedgerFilter filter, int top)
    {
        if (!Dimensions.TryGetValue(dimension, out var dim))
            throw new ArgumentException($"Unknown dimension '{dimension}'.", nameof(dimension));
        if (direction is not ("in" or "out"))
            throw new ArgumentException("Direction must be 'in' or 'out'.", nameof(direction));

        var allocate = NeedsLineAllocation(dimension, filter);
        var (where, args) = BuildWhere(filter with { Direction = direction }, allocated: allocate);
        args.Add("Top", Math.Clamp(top, 1, 100));
        var sign = direction == "out" ? "-" : "";
        var source = allocate ? LineAllocatedLedgerSql : "Finance.vCashLedgerDetail d";
        await using var conn = new SqlConnection(_connectionString);
        var rows = (await conn.QueryAsync<(string? Key, string? Label, decimal AmountUsd, int EntryCount)>($"""
            SELECT {dim.Key} AS [Key], MAX({dim.Label}) AS Label,
                   SUM({sign}AmountUsd) AS AmountUsd, COUNT(DISTINCT LedgerEntryID) AS EntryCount
            FROM {source}
            {where}
            GROUP BY {dim.Key}
            ORDER BY SUM({sign}AmountUsd) DESC
            """, args)).ToList();
        // An allocated entry spans several groups; the total entry count must count it once.
        var count = allocate
            ? await conn.ExecuteScalarAsync<int>($"SELECT COUNT(DISTINCT LedgerEntryID) FROM {source} {where}", args)
            : rows.Sum(r => r.EntryCount);

        var total = rows.Sum(r => r.AmountUsd);
        BreakdownRow ToRow(string? key, string? label, decimal amount, int entries) =>
            new(key, label ?? (key == null ? "(unattributed)" : key), amount, entries,
                total == 0 ? 0 : Math.Round(amount / total, 4));

        var limit = args.Get<int>("Top");
        var shown = rows.Take(limit).Select(r => ToRow(r.Key, r.Label, r.AmountUsd, r.EntryCount)).ToList();
        var rest = rows.Skip(limit).ToList();
        var other = rest.Count == 0 ? null
            : ToRow(null, $"Other ({rest.Count})", rest.Sum(r => r.AmountUsd), rest.Sum(r => r.EntryCount));
        return new Breakdown(dimension, direction, total, count, shown, other);
    }

    public async Task<WorkingCapital> GetWorkingCapitalAsync()
    {
        await using var conn = new SqlConnection(_connectionString);
        var cash = (await conn.QueryAsync<BankAccountBalance>(BankService.AccountsSql)).Sum(a => a.BalanceUsd);
        using var grid = await conn.QueryMultipleAsync("""
            SELECT ISNULL(SUM(CASE WHEN p.FinishedGoodsFlag = 1 THEN pi.Quantity * p.StandardCost END), 0),
                   ISNULL(SUM(CASE WHEN p.FinishedGoodsFlag = 0 THEN pi.Quantity * p.StandardCost END), 0)
            FROM Production.ProductInventory pi
            JOIN Production.Product p ON p.ProductID = pi.ProductID;

            SELECT COUNT(*), ISNULL(SUM(-l.AmountUsd), 0)
            FROM Finance.CashLedger l
            JOIN Purchasing.PurchaseOrderHeader poh ON poh.PurchaseOrderID = l.PurchaseOrderID
            WHERE l.Category = 'Procurement' AND poh.Status = 2;

            SELECT CASE WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 24 THEN '< 1 day'
                        WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 72 THEN '1-3 days'
                        WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 168 THEN '3-7 days'
                        ELSE '> 7 days' END AS Label,
                   COUNT(*) AS OrderCount, ISNULL(SUM(SubTotal), 0) AS AmountUsd
            FROM Sales.SalesOrderHeader
            WHERE Status IN (1, 2, 3)
            GROUP BY CASE WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 24 THEN '< 1 day'
                          WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 72 THEN '1-3 days'
                          WHEN DATEDIFF(hour, OrderDate, SYSUTCDATETIME()) < 168 THEN '3-7 days'
                          ELSE '> 7 days' END;

            SELECT AVG(CAST(DATEDIFF(minute, soh.OrderDate, l.OccurredAt) AS float)) / 60.0
            FROM Finance.CashLedger l
            JOIN Sales.SalesOrderHeader soh ON soh.SalesOrderID = l.SalesOrderID
            WHERE l.Category = 'Revenue' AND l.OccurredAt >= DATEADD(day, -30, SYSUTCDATETIME());

            SELECT AVG(CAST(DATEDIFF(minute, l.OccurredAt, poh.ModifiedDate) AS float)) / 60.0
            FROM Finance.CashLedger l
            JOIN Purchasing.PurchaseOrderHeader poh ON poh.PurchaseOrderID = l.PurchaseOrderID
            WHERE l.Category = 'Procurement' AND poh.Status = 4 AND poh.ModifiedDate >= l.OccurredAt
              AND l.OccurredAt >= DATEADD(day, -30, SYSUTCDATETIME());

            SELECT ISNULL(SUM(CASE WHEN Category = 'Revenue' THEN AmountUsd END), 0),
                   ISNULL(SUM(CASE WHEN Category IN ('Procurement', 'ProcurementRefund') THEN -AmountUsd END), 0)
            FROM Finance.CashLedger;
            """);
        var inventory = await grid.ReadSingleAsync<(decimal Finished, decimal Components)>();
        var inTransit = await grid.ReadSingleAsync<(int Count, decimal Usd)>();
        var order = new[] { "< 1 day", "1-3 days", "3-7 days", "> 7 days" };
        var aging = (await grid.ReadAsync<AgingBucket>()).OrderBy(b => Array.IndexOf(order, b.Label)).ToList();
        var orderToCash = await grid.ReadSingleAsync<double?>();
        var paidBeforeReceipt = await grid.ReadSingleAsync<double?>();
        var flows = await grid.ReadSingleAsync<(decimal Revenue, decimal Procurement)>();

        return new WorkingCapital(
            cash, inventory.Finished, inventory.Components, inTransit.Count, inTransit.Usd,
            aging.Sum(a => a.OrderCount), aging.Sum(a => a.AmountUsd), aging,
            orderToCash, paidBeforeReceipt, flows.Revenue, flows.Procurement);
    }

    public async Task<LedgerPage> GetLedgerAsync(LedgerFilter filter, long? after, int first)
    {
        var (where, args) = BuildWhere(filter);
        var pageWhere = after.HasValue ? (where.Length == 0 ? "WHERE " : where + " AND ") + "LedgerEntryID < @After" : where;
        args.Add("After", after);
        args.Add("Take", Math.Clamp(first, 1, 200) + 1);

        await using var conn = new SqlConnection(_connectionString);
        var rows = (await conn.QueryAsync<LedgerEntry>(
            $"SELECT TOP (@Take) * FROM Finance.vCashLedgerDetail d {pageWhere} ORDER BY LedgerEntryID DESC", args)).ToList();
        var summary = await conn.QuerySingleAsync<(int Count, decimal Total)>(
            $"SELECT COUNT(*), ISNULL(SUM(AmountUsd), 0) FROM Finance.vCashLedgerDetail d {where}", args);

        var take = Math.Clamp(first, 1, 200);
        var page = rows.Take(take).ToList();
        long? next = rows.Count > take ? page[^1].LedgerEntryId : null;
        return new LedgerPage(page, next, summary.Count, summary.Total);
    }

    public async Task<LedgerEntryDetail?> GetLedgerEntryAsync(long id)
    {
        await using var conn = new SqlConnection(_connectionString);
        var entry = await conn.QuerySingleOrDefaultAsync<LedgerEntry>(
            "SELECT * FROM Finance.vCashLedgerDetail WHERE LedgerEntryID = @Id", new { Id = id });
        if (entry == null) return null;

        var related = (await conn.QueryAsync<LedgerEntry>("""
            SELECT TOP (50) * FROM Finance.vCashLedgerDetail
            WHERE LedgerEntryID <> @Id
              AND ((@So IS NOT NULL AND SalesOrderID = @So)
                OR (@Po IS NOT NULL AND PurchaseOrderID = @Po)
                OR (@Wo IS NOT NULL AND WorkOrderID = @Wo))
            ORDER BY LedgerEntryID DESC
            """, new { Id = id, So = entry.SalesOrderId, Po = entry.PurchaseOrderId, Wo = entry.WorkOrderId })).ToList();
        return new LedgerEntryDetail(entry, related);
    }

    /// <summary>Builds a parameterized filter for the selected ledger source.</summary>
    /// <param name="f">Ledger filters to apply.</param>
    /// <param name="allocated">
    /// True when the source is <see cref="LineAllocatedLedgerSql"/>, whose rows already carry the
    /// line product. Otherwise the source must be aliased <c>d</c>, and product filters also match
    /// order-level entries through their purchase/sales order lines.
    /// </param>
    internal static (string Where, DynamicParameters Args) BuildWhere(LedgerFilter f, bool allocated = false)
    {
        var clauses = new List<string>();
        var args = new DynamicParameters();
        void Add(string clause, string name, object? value)
        {
            if (value == null) return;
            clauses.Add(clause);
            args.Add(name, value);
        }
        void AddProduct(string column, string lineMatch, string name, object? value)
        {
            if (value == null) return;
            if (allocated)
            {
                Add($"{column} = @{name}", name, value);
                return;
            }
            const string lineProduct = """
                JOIN Production.Product lp ON lp.ProductID = l.ProductID
                LEFT JOIN Production.ProductSubcategory lsc
                       ON lsc.ProductSubcategoryID = lp.ProductSubcategoryID AND RTRIM(lsc.CultureID) = 'en'
                """;
            Add($"""
                ({column} = @{name}
                 OR (d.ProductID IS NULL AND (
                     EXISTS (SELECT 1 FROM Purchasing.PurchaseOrderDetail l {lineProduct}
                             WHERE l.PurchaseOrderID = d.PurchaseOrderID AND {lineMatch} = @{name})
                  OR (d.PurchaseOrderID IS NULL AND EXISTS (SELECT 1 FROM Sales.SalesOrderDetail l {lineProduct}
                             WHERE l.SalesOrderID = d.SalesOrderID AND {lineMatch} = @{name})))))
                """, name, value);
        }

        if (!f.IncludeOpening && f.Category != CashCategories.Opening) clauses.Add("Category <> 'Opening'");
        Add("Category = @Category", "Category", f.Category);
        if (f.Direction == "in") clauses.Add("AmountUsd > 0");
        if (f.Direction == "out") clauses.Add("AmountUsd < 0");
        Add("CurrencyCode = @CurrencyCode", "CurrencyCode", f.CurrencyCode?.ToUpperInvariant());
        Add("Channel = @Channel", "Channel", f.Channel?.ToUpperInvariant());
        Add("SourceType = @SourceType", "SourceType", f.SourceType);
        Add("DepartmentName = @Department", "Department", f.Department);
        Add("TerritoryGroup = @TerritoryGroup", "TerritoryGroup", f.TerritoryGroup);
        Add("VendorID = @VendorId", "VendorId", f.VendorId);
        AddProduct("ProductID", "lp.ProductID", "ProductId", f.ProductId);
        AddProduct("ProductCategoryID", "ISNULL(lsc.ProductCategoryID, 0)", "ProductCategoryId", f.ProductCategoryId);
        AddProduct("ProductSubcategoryID", "ISNULL(lp.ProductSubcategoryID, 0)", "ProductSubcategoryId", f.ProductSubcategoryId);
        Add("EmployeeID = @EmployeeId", "EmployeeId", f.EmployeeId);
        Add("LocationID = @LocationId", "LocationId", f.LocationId);
        Add("TerritoryID = @TerritoryId", "TerritoryId", f.TerritoryId);
        Add("StoreID = @StoreId", "StoreId", f.StoreId);
        Add("SalesOrderID = @SalesOrderId", "SalesOrderId", f.SalesOrderId);
        Add("PurchaseOrderID = @PurchaseOrderId", "PurchaseOrderId", f.PurchaseOrderId);
        Add("WorkOrderID = @WorkOrderId", "WorkOrderId", f.WorkOrderId);
        Add("OccurredAt >= @From", "From", f.From);
        Add("OccurredAt <= @To", "To", f.To);
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            clauses.Add("(Description LIKE @Search ESCAPE '\\' OR ReferenceId LIKE @Search ESCAPE '\\')");
            var term = f.Search.Trim();
            term = term[..Math.Min(term.Length, 100)];
            var escaped = term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
            args.Add("Search", $"%{escaped}%");
        }
        return (clauses.Count == 0 ? "" : "WHERE " + string.Join(" AND ", clauses), args);
    }
}
