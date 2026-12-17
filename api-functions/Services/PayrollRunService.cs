using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record PayrollRunDto(int PayrollRunId, int PayPeriodId, string StartDate, string EndDate, string Status,
    decimal TotalAmount, string CreatedBy, DateTime CreatedAt, string? ApprovedBy, DateTime? ApprovedAt, DateTime? PostedAt, int Lines);

public sealed record PayrollLineDto(int BusinessEntityId, string FullName, string? Department, decimal SalariedAmount,
    decimal TimecardHours, decimal OperationPostedAmount, decimal IndirectAmount, decimal OvertimePremium,
    decimal PaidLeaveAmount, decimal AmountToPost);

public sealed record PayrollRunDetail(int PayrollRunId, int PayPeriodId, string StartDate, string EndDate, string Status,
    decimal TotalAmount, string CreatedBy, DateTime CreatedAt, string? ApprovedBy, DateTime? ApprovedAt, DateTime? PostedAt,
    IReadOnlyList<PayrollLineDto> Lines);

internal sealed class PayrollRunRow
{
    public int PayrollRunID { get; set; }
    public int PayPeriodID { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Status { get; set; } = "";
    public decimal TotalAmount { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? PostedAt { get; set; }
    public int Lines { get; set; }

    public PayrollRunDto ToDto() => new(PayrollRunID, PayPeriodID, PeopleFormat.Date(StartDate), PeopleFormat.Date(EndDate), Status,
        TotalAmount, CreatedBy, CreatedAt, ApprovedBy, ApprovedAt, PostedAt, Lines);
}

internal sealed class PayrollRunStatusRow
{
    public int PayrollRunID { get; set; }
    public string Status { get; set; } = "";
}

internal sealed class PayrollLineRow
{
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public string? Department { get; set; }
    public decimal SalariedAmount { get; set; }
    public decimal TimecardHours { get; set; }
    public decimal OperationPostedAmount { get; set; }
    public decimal IndirectAmount { get; set; }
    public decimal OvertimePremium { get; set; }
    public decimal PaidLeaveAmount { get; set; }
    public decimal AmountToPost { get; set; }
}

internal sealed class PayrollSourceRow
{
    public int BusinessEntityID { get; set; }
    public bool SalariedFlag { get; set; }
    public decimal Rate { get; set; }
    public int PayFrequency { get; set; }
    public decimal RegularHours { get; set; }
    public decimal OvertimeHours { get; set; }
    public decimal PaidLeaveHours { get; set; }
    public decimal OperationPosted { get; set; }
}

/// <summary>
/// Payroll runs per pay period: Draft computation (<see cref="PayrollCalculator"/>) and approval,
/// which posts each line's remainder to the cash ledger (Category Payroll, SourceType PayrollRun).
/// </summary>
public class PayrollRunService : PeopleServiceBase
{
    public const string SourceType = "PayrollRun";
    private readonly BankService _bank;

    public PayrollRunService(string connectionString, WebPubSubService? webPubSub, BankService bank, ILogger<PayrollRunService> logger)
        : base(connectionString, webPubSub, logger)
    {
        _bank = bank;
    }

    public static string ReferenceId(int payrollRunId, int businessEntityId) => $"PAYRUN-{payrollRunId}-{businessEntityId}";

    private const string RunSelect = """
        SELECT r.PayrollRunID, r.PayPeriodID, p.StartDate, p.EndDate, r.Status, r.TotalAmount, r.CreatedBy, r.CreatedAt,
               r.ApprovedBy, r.ApprovedAt, r.PostedAt,
               (SELECT COUNT(*) FROM People.PayrollLine l WHERE l.PayrollRunID = r.PayrollRunID) AS Lines
        FROM People.PayrollRun r JOIN People.PayPeriod p ON p.PayPeriodID = r.PayPeriodID
        """;

    public async Task<IReadOnlyList<PayrollRunDto>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<PayrollRunRow>(new CommandDefinition(
            "SELECT TOP 50 * FROM (" + RunSelect + ") q ORDER BY q.StartDate DESC", cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<PayrollRunDetail?> GetAsync(int payrollRunId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        return await LoadDetailAsync(conn, payrollRunId, ct);
    }

    private static async Task<PayrollRunDetail?> LoadDetailAsync(SqlConnection conn, int payrollRunId, CancellationToken ct)
    {
        var run = await conn.QuerySingleOrDefaultAsync<PayrollRunRow>(new CommandDefinition(
            RunSelect + " WHERE r.PayrollRunID = @payrollRunId", new { payrollRunId }, cancellationToken: ct));
        if (run == null) return null;
        var lines = await conn.QueryAsync<PayrollLineRow>(new CommandDefinition("""
            SELECT l.BusinessEntityID, d.FullName, d.Department, l.SalariedAmount, l.TimecardHours, l.OperationPostedAmount,
                   l.IndirectAmount, l.OvertimePremium, l.PaidLeaveAmount, l.AmountToPost
            FROM People.PayrollLine l
            LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = l.BusinessEntityID
            WHERE l.PayrollRunID = @payrollRunId
            ORDER BY l.AmountToPost DESC, l.BusinessEntityID
            """, new { payrollRunId }, cancellationToken: ct));
        return new PayrollRunDetail(run.PayrollRunID, run.PayPeriodID, PeopleFormat.Date(run.StartDate), PeopleFormat.Date(run.EndDate),
            run.Status, run.TotalAmount, run.CreatedBy, run.CreatedAt, run.ApprovedBy, run.ApprovedAt, run.PostedAt,
            lines.Select(l => new PayrollLineDto(l.BusinessEntityID, l.FullName ?? $"Employee {l.BusinessEntityID}", l.Department,
                l.SalariedAmount, l.TimecardHours, l.OperationPostedAmount, l.IndirectAmount, l.OvertimePremium, l.PaidLeaveAmount,
                l.AmountToPost)).ToList());
    }

    /// <summary>Creates (or recomputes a Draft) run for the pay period. Approved/Posted runs → 409.</summary>
    public async Task<PayrollRunDetail> CreateAsync(int payPeriodId, string user, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var period = await conn.QuerySingleOrDefaultAsync<PayPeriodRow>(new CommandDefinition(
            "SELECT PayPeriodID, StartDate, EndDate, Status FROM People.PayPeriod WHERE PayPeriodID = @payPeriodId",
            new { payPeriodId }, cancellationToken: ct))
            ?? throw new PeopleValidationException("Pay period not found.", notFound: true);
        if (period.StartDate > DateTime.UtcNow.Date)
            throw new PeopleValidationException("The pay period has not started yet.");

        var sources = (await conn.QueryAsync<PayrollSourceRow>(new CommandDefinition("""
            WITH tc AS (
                SELECT BusinessEntityID, SUM(RegularHours) AS RegularHours, SUM(OvertimeHours) AS OvertimeHours
                FROM People.Timecard
                WHERE PayPeriodID = @payPeriodId AND Status IN ('Approved', 'Corrected')
                GROUP BY BusinessEntityID
            ),
            leave AS (
                SELECT BusinessEntityID,
                       SUM(Hours * (DATEDIFF(day,
                                CASE WHEN StartDate > @start THEN StartDate ELSE @start END,
                                CASE WHEN EndDate < @end THEN EndDate ELSE @end END) + 1)
                           / CONVERT(decimal(9, 2), DATEDIFF(day, StartDate, EndDate) + 1)) AS PaidLeaveHours
                FROM People.TimeOffRequest
                WHERE Status = 'Approved' AND Type IN ('Vacation', 'Sick') AND StartDate <= @end AND EndDate >= @start
                GROUP BY BusinessEntityID
            ),
            posted AS (
                SELECT EmployeeID AS BusinessEntityID, -SUM(AmountUsd) AS OperationPosted
                FROM Finance.CashLedger
                WHERE Category = 'Payroll' AND SourceType <> 'PayrollRun' AND EmployeeID IS NOT NULL
                  AND OccurredAt >= @start AND OccurredAt < DATEADD(day, 1, CONVERT(datetime2, @end))
                GROUP BY EmployeeID
            )
            SELECT e.BusinessEntityID, CAST(e.SalariedFlag AS bit) AS SalariedFlag, pay.Rate, CAST(pay.PayFrequency AS int) AS PayFrequency,
                   ISNULL(tc.RegularHours, 0) AS RegularHours, ISNULL(tc.OvertimeHours, 0) AS OvertimeHours,
                   ISNULL(leave.PaidLeaveHours, 0) AS PaidLeaveHours, ISNULL(posted.OperationPosted, 0) AS OperationPosted
            FROM HumanResources.Employee e
            CROSS APPLY (SELECT TOP 1 h.Rate, h.PayFrequency FROM HumanResources.EmployeePayHistory h
                         WHERE h.BusinessEntityID = e.BusinessEntityID
                         ORDER BY CASE WHEN h.RateChangeDate <= @end THEN 0 ELSE 1 END, h.RateChangeDate DESC) pay
            LEFT JOIN tc ON tc.BusinessEntityID = e.BusinessEntityID
            LEFT JOIN leave ON leave.BusinessEntityID = e.BusinessEntityID
            LEFT JOIN posted ON posted.BusinessEntityID = e.BusinessEntityID
            WHERE (e.CurrentFlag = 1 AND e.SalariedFlag = 1) OR tc.BusinessEntityID IS NOT NULL OR leave.BusinessEntityID IS NOT NULL
            """, new { payPeriodId, start = period.StartDate, end = period.EndDate }, cancellationToken: ct, commandTimeout: 120))).ToList();

        var lines = BuildLines(sources, period.StartDate, period.EndDate);
        var total = lines.Sum(l => l.AmountToPost);

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        var existing = await conn.QuerySingleOrDefaultAsync<PayrollRunStatusRow>(new CommandDefinition(
            "SELECT PayrollRunID, Status FROM People.PayrollRun WITH (UPDLOCK, HOLDLOCK) WHERE PayPeriodID = @payPeriodId",
            new { payPeriodId }, tx, cancellationToken: ct));
        int runId;
        if (existing is { } run && run.PayrollRunID > 0)
        {
            if (run.Status != "Draft")
                throw new PeopleValidationException($"Payroll run {run.PayrollRunID} is already {run.Status}.", conflict: true);
            runId = run.PayrollRunID;
            await conn.ExecuteAsync(new CommandDefinition("DELETE FROM People.PayrollLine WHERE PayrollRunID = @runId",
                new { runId }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE People.PayrollRun SET TotalAmount = @total, CreatedBy = @user, CreatedAt = SYSUTCDATETIME() WHERE PayrollRunID = @runId",
                new { runId, total, user = Actor(user) }, tx, cancellationToken: ct));
        }
        else
        {
            runId = await conn.QuerySingleAsync<int>(new CommandDefinition("""
                INSERT INTO People.PayrollRun (PayPeriodID, Status, CreatedBy, TotalAmount)
                OUTPUT INSERTED.PayrollRunID VALUES (@payPeriodId, 'Draft', @user, @total)
                """, new { payPeriodId, user = Actor(user), total }, tx, cancellationToken: ct));
        }

        if (lines.Count > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO People.PayrollLine (PayrollRunID, BusinessEntityID, SalariedAmount, TimecardHours, OperationPostedAmount,
                    IndirectAmount, OvertimePremium, PaidLeaveAmount, AmountToPost)
                VALUES (@RunId, @BusinessEntityId, @SalariedAmount, @TimecardHours, @OperationPostedAmount, @IndirectAmount,
                    @OvertimePremium, @PaidLeaveAmount, @AmountToPost)
                """, lines.Select(l => new
            {
                RunId = runId, l.BusinessEntityId, l.SalariedAmount, l.TimecardHours, l.OperationPostedAmount, l.IndirectAmount,
                l.OvertimePremium, l.PaidLeaveAmount, l.AmountToPost,
            }), tx, cancellationToken: ct, commandTimeout: 120));
        }
        await tx.CommitAsync(ct);

        Logger.LogInformation("[People] Payroll run {RunId} computed for period {PayPeriodId} by {User}: {Lines} line(s).",
            runId, payPeriodId, user, lines.Count);
        await PublishPeopleChangedAsync();
        return (await LoadDetailAsync(conn, runId, ct))!;
    }

    internal static IReadOnlyList<PayrollLineResult> BuildLines(IEnumerable<PayrollSourceRow> sources, DateTime start, DateTime end)
    {
        var standard = PayrollCalculator.StandardHours(start, end);
        return sources
            .Select(s => PayrollCalculator.Compute(new PayrollInput(s.BusinessEntityID, s.SalariedFlag, s.Rate, s.PayFrequency, standard,
                s.RegularHours, s.OvertimeHours, Math.Round(s.PaidLeaveHours, 2), s.OperationPosted)))
            .Where(l => l.AmountToPost > 0 || l.TimecardHours > 0 || l.OperationPostedAmount > 0)
            .ToList();
    }

    /// <summary>
    /// Approves a run and posts each non-zero line (idempotent per ReferenceId PAYRUN-{run}-{employee}).
    /// A Posted run returns unchanged; an Approved run (partially posted) resumes posting.
    /// </summary>
    public async Task<PayrollRunDetail> ApproveAsync(int payrollRunId, string user, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var detail = await LoadDetailAsync(conn, payrollRunId, ct)
            ?? throw new PeopleValidationException("Payroll run not found.", notFound: true);
        if (detail.Status == "Posted")
            return detail;

        if (detail.Status == "Draft")
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE People.PayrollRun SET Status = 'Approved', ApprovedBy = @user, ApprovedAt = SYSUTCDATETIME()
                WHERE PayrollRunID = @payrollRunId AND Status = 'Draft'
                """, new { payrollRunId, user = Actor(user) }, cancellationToken: ct));
        }

        var posted = 0;
        foreach (var line in detail.Lines.Where(l => l.AmountToPost > 0))
        {
            ct.ThrowIfCancellationRequested();
            var entry = await _bank.PostTransactionAsync(new BankTransactionRequest(
                CurrencyCode: "USD",
                Amount: -line.AmountToPost,
                Description: $"Payroll run {payrollRunId} ({detail.StartDate} to {detail.EndDate})",
                ReferenceId: ReferenceId(payrollRunId, line.BusinessEntityId),
                Category: CashCategories.Payroll,
                TransactionType: "payroll",
                SourceType: SourceType,
                EmployeeId: line.BusinessEntityId));
            if (entry != null) posted++;
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE People.PayrollRun SET Status = 'Posted', PostedAt = SYSUTCDATETIME()
            WHERE PayrollRunID = @payrollRunId AND Status = 'Approved'
            """, new { payrollRunId }, cancellationToken: ct));
        Logger.LogInformation("[People] Payroll run {RunId} posted by {User}: {Posted} new ledger entr(ies).", payrollRunId, user, posted);
        await PublishPeopleChangedAsync();
        return (await LoadDetailAsync(conn, payrollRunId, ct))!;
    }
}
