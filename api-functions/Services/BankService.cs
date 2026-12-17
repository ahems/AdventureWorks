using System.Data;
using Dapper;
using Microsoft.ApplicationInsights;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>Fixed cash-ledger taxonomy; mirrors CK_FinanceCashLedger_Category.</summary>
public static class CashCategories
{
    public const string Opening = "Opening";
    public const string Revenue = "Revenue";
    public const string Procurement = "Procurement";
    public const string ProcurementRefund = "ProcurementRefund";
    public const string ManufacturingOverhead = "ManufacturingOverhead";
    public const string Payroll = "Payroll";
    public const string Scrap = "Scrap";
    public const string WarehouseDamage = "WarehouseDamage";
    public const string Adjustment = "Adjustment";

    public static readonly IReadOnlyList<string> All =
    [
        Opening, Revenue, Procurement, ProcurementRefund, ManufacturingOverhead,
        Payroll, Scrap, WarehouseDamage, Adjustment,
    ];
}

public record BankAccountBalance(
    string CurrencyCode,
    string CurrencyName,
    decimal Balance,
    decimal BalanceUsd,
    decimal OpeningBalance);

public record BankTransaction(
    long LedgerEntryId,
    string ReferenceId,
    DateTime OccurredAt,
    string CurrencyCode,
    decimal AmountLocal,
    decimal AmountUsd,
    decimal BalanceAfter,
    string Category,
    string TransactionType,
    string Description);

/// <summary>
/// One real-world cash event. <see cref="ReferenceId"/> is the idempotency key: posting the
/// same reference twice is a no-op. Dimensions drive the finance drill-downs; sales, purchase
/// and work orders are enriched in SQL from the source document when only its ID is given.
/// </summary>
public record BankTransactionRequest(
    string CurrencyCode,
    decimal Amount,
    string Description,
    string ReferenceId,
    string Category,
    string TransactionType,
    string SourceType,
    int? VendorId = null,
    int? ProductId = null,
    int? SalesOrderId = null,
    int? PurchaseOrderId = null,
    int? WorkOrderId = null,
    int? StoreId = null,
    int? TerritoryId = null,
    short? LocationId = null,
    int? EmployeeId = null);

/// <summary>
/// Company cash ledger backed by the <c>Finance</c> SQL schema (seed-job
/// <c>AdventureWorks-Finance-AI.sql</c>). Every post is atomic and idempotent in
/// <c>Finance.usp_PostCashEntry</c>; the opening balance is seeded by the seed job.
/// Committed changes reach browsers through Change Event Streaming, not this class.
/// </summary>
public class BankService
{
    private readonly string _connectionString;
    private readonly ILogger<BankService> _logger;
    private readonly TelemetryClient _telemetry;

    public BankService(string connectionString, ILogger<BankService> logger, TelemetryClient telemetry)
    {
        _connectionString = connectionString;
        _logger = logger;
        _telemetry = telemetry;
    }

    /// <summary>
    /// Posts a credit (positive) or debit (negative). Returns null when the reference was
    /// already posted, so redelivered queue messages never double-count cash.
    /// </summary>
    public virtual async Task<BankTransaction?> PostTransactionAsync(BankTransactionRequest request)
    {
        Validate(request);

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        var parameters = new DynamicParameters(new
        {
            request.ReferenceId,
            CurrencyCode = request.CurrencyCode.Trim().ToUpperInvariant(),
            AmountLocal = request.Amount,
            request.Category,
            request.TransactionType,
            request.SourceType,
            request.Description,
            VendorID = request.VendorId,
            ProductID = request.ProductId,
            SalesOrderID = request.SalesOrderId,
            PurchaseOrderID = request.PurchaseOrderId,
            WorkOrderID = request.WorkOrderId,
            StoreID = request.StoreId,
            TerritoryID = request.TerritoryId,
            LocationID = request.LocationId,
            EmployeeID = request.EmployeeId,
        });
        parameters.Add("Inserted", dbType: DbType.Boolean, direction: ParameterDirection.Output);

        var entry = await conn.QuerySingleAsync<BankTransaction>(
            "Finance.usp_PostCashEntry", parameters, commandType: CommandType.StoredProcedure);
        if (!parameters.Get<bool>("Inserted"))
        {
            _logger.LogInformation("[Finance] Cash reference {ReferenceId} already posted; skipped duplicate.", request.ReferenceId);
            return null;
        }

        _telemetry.TrackEvent("CashLedgerEntry", new Dictionary<string, string>
        {
            ["category"] = entry.Category,
            ["currency"] = entry.CurrencyCode,
            ["amountUsd"] = entry.AmountUsd.ToString("F2"),
        });
        return entry;
    }

    /// <summary>
    /// Posts without failing the caller's business flow; cash is a side effect of operations.
    /// </summary>
    public async Task TryPostAsync(BankTransactionRequest request)
    {
        try
        {
            await PostTransactionAsync(request);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Finance] Failed to post {Category} cash entry {ReferenceId}; continuing.",
                request.Category, request.ReferenceId);
        }
    }

    public async Task<IReadOnlyList<BankAccountBalance>> GetAllAccountsAsync()
    {
        await using var conn = new SqlConnection(_connectionString);
        var rows = await conn.QueryAsync<BankAccountBalance>(AccountsSql);
        return rows.ToList();
    }

    internal static void Validate(BankTransactionRequest request)
    {
        if (request.Amount == 0m)
            throw new ArgumentException("Cash amount must be non-zero.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ReferenceId) || request.ReferenceId.Length > 100)
            throw new ArgumentException("A reference of at most 100 characters is required.", nameof(request));
        if (!CashCategories.All.Contains(request.Category) || request.Category == CashCategories.Opening)
            throw new ArgumentException($"Unsupported cash category '{request.Category}'.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.CurrencyCode) || request.CurrencyCode.Trim().Length != 3)
            throw new ArgumentException("A three-letter currency code is required.", nameof(request));
    }

    // Sales.CurrencyRate stores foreign units per 1 USD; convert balances with the latest rate.
    internal const string AccountsSql = """
        SELECT RTRIM(a.CurrencyCode) AS CurrencyCode, a.CurrencyName, a.Balance,
               CAST(ROUND(a.Balance / COALESCE(fx.AverageRate, 1), 2) AS decimal(19, 4)) AS BalanceUsd,
               a.OpeningBalance
        FROM Finance.Account a
        OUTER APPLY (
            SELECT TOP (1) cr.AverageRate
            FROM Sales.CurrencyRate cr
            WHERE a.CurrencyCode <> N'USD' AND cr.FromCurrencyCode = N'USD' AND cr.ToCurrencyCode = a.CurrencyCode
            ORDER BY cr.CurrencyRateDate DESC) fx
        ORDER BY CASE WHEN a.CurrencyCode = N'USD' THEN 0 ELSE 1 END, a.CurrencyCode
        """;
}
