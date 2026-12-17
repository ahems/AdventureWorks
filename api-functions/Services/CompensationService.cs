using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record PayBand(string JobTitle, int Count, decimal? Min, decimal? Median, decimal? Max, int PayFrequency, bool Suppressed);

public sealed record DepartmentPay(string Department, int Headcount, int Hourly, int Salaried, decimal? AnnualisedPay, bool Suppressed);

public sealed record PayChangeItem(int BusinessEntityId, string FullName, string RateChangeDate, decimal Rate, decimal? PreviousRate);

public sealed record EquityGroup(string Dimension, string Group, int Count, decimal? MedianRate, bool Suppressed);

public sealed record PayReconciliation(int PayPeriodId, string StartDate, string EndDate, decimal TimecardPay, decimal SalariedPay,
    decimal OperationPosted, decimal PayrollRunPosted, decimal Gap);

public sealed record CompensationSummary(IReadOnlyList<PayBand> Bands, IReadOnlyList<DepartmentPay> Departments,
    IReadOnlyList<PayChangeItem> RecentChanges, IReadOnlyList<EquityGroup> Equity, IReadOnlyList<PayReconciliation> Reconciliation);

public sealed record PayHistoryItem(string RateChangeDate, decimal Rate, int PayFrequency);

/// <summary>Current-rate row used for aggregates. Deliberately carries no gender, age or marital status.</summary>
public sealed class CompensationRow
{
    public int BusinessEntityID { get; set; }
    public string? JobTitle { get; set; }
    public string? Department { get; set; }
    public string? Shift { get; set; }
    public bool SalariedFlag { get; set; }
    public DateTime HireDate { get; set; }
    public decimal Rate { get; set; }
    public int PayFrequency { get; set; }
}

internal sealed class PayChangeRow
{
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public DateTime RateChangeDate { get; set; }
    public decimal Rate { get; set; }
    public decimal? PreviousRate { get; set; }
}

internal sealed class ReconciliationRow
{
    public int PayPeriodID { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public decimal TimecardPay { get; set; }
    public decimal SalariedRate { get; set; }
    public decimal OperationPosted { get; set; }
    public decimal PayrollRunPosted { get; set; }
}

/// <summary>Compensation reads (k-anonymous aggregates) and pay changes. All routes need people.pay.*.</summary>
public class CompensationService : PeopleServiceBase
{
    public CompensationService(string connectionString, WebPubSubService? webPubSub, ILogger<CompensationService> logger)
        : base(connectionString, webPubSub, logger)
    {
    }

    public async Task<CompensationSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT d.BusinessEntityID, d.JobTitle, d.Department, d.Shift, CAST(d.SalariedFlag AS bit) AS SalariedFlag, d.HireDate,
                   pay.Rate, CAST(pay.PayFrequency AS int) AS PayFrequency
            FROM HumanResources.vEmployeeDirectory d
            CROSS APPLY (SELECT TOP 1 h.Rate, h.PayFrequency FROM HumanResources.EmployeePayHistory h
                         WHERE h.BusinessEntityID = d.BusinessEntityID ORDER BY h.RateChangeDate DESC) pay
            WHERE d.CurrentFlag = 1;

            SELECT TOP 20 h.BusinessEntityID, d.FullName, h.RateChangeDate, h.Rate,
                   (SELECT TOP 1 p.Rate FROM HumanResources.EmployeePayHistory p
                    WHERE p.BusinessEntityID = h.BusinessEntityID AND p.RateChangeDate < h.RateChangeDate
                    ORDER BY p.RateChangeDate DESC) AS PreviousRate
            FROM HumanResources.EmployeePayHistory h
            LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = h.BusinessEntityID
            ORDER BY h.RateChangeDate DESC, h.BusinessEntityID;

            SELECT TOP 6 pp.PayPeriodID, pp.StartDate, pp.EndDate,
                   ISNULL((SELECT SUM((t.RegularHours + t.OvertimeHours) * r.Rate)
                           FROM People.Timecard t
                           JOIN HumanResources.Employee e ON e.BusinessEntityID = t.BusinessEntityID AND e.SalariedFlag = 0
                           CROSS APPLY (SELECT TOP 1 h.Rate FROM HumanResources.EmployeePayHistory h
                                        WHERE h.BusinessEntityID = t.BusinessEntityID ORDER BY h.RateChangeDate DESC) r
                           WHERE t.PayPeriodID = pp.PayPeriodID AND t.Status IN ('Approved', 'Corrected')), 0) AS TimecardPay,
                   ISNULL((SELECT SUM(r.Rate)
                           FROM HumanResources.Employee e
                           CROSS APPLY (SELECT TOP 1 h.Rate FROM HumanResources.EmployeePayHistory h
                                        WHERE h.BusinessEntityID = e.BusinessEntityID ORDER BY h.RateChangeDate DESC) r
                           WHERE e.CurrentFlag = 1 AND e.SalariedFlag = 1), 0) AS SalariedRate,
                   ISNULL((SELECT -SUM(l.AmountUsd) FROM Finance.CashLedger l
                           WHERE l.Category = 'Payroll' AND l.SourceType <> 'PayrollRun'
                             AND l.OccurredAt >= pp.StartDate AND l.OccurredAt < DATEADD(day, 1, CONVERT(datetime2, pp.EndDate))), 0) AS OperationPosted,
                   ISNULL((SELECT SUM(run.TotalAmount) FROM People.PayrollRun run
                           WHERE run.PayPeriodID = pp.PayPeriodID AND run.Status = 'Posted'), 0) AS PayrollRunPosted
            FROM People.PayPeriod pp
            WHERE pp.StartDate <= CONVERT(date, SYSUTCDATETIME())
            ORDER BY pp.StartDate DESC;
            """, cancellationToken: ct, commandTimeout: 120));

        var rows = (await grid.ReadAsync<CompensationRow>()).ToList();
        var changes = (await grid.ReadAsync<PayChangeRow>()).ToList();
        var periods = (await grid.ReadAsync<ReconciliationRow>()).ToList();

        var reconciliation = periods.Select(p =>
        {
            var salaried = Math.Round(p.SalariedRate * PayrollCalculator.StandardHours(p.StartDate, p.EndDate), 2);
            var timecard = Math.Round(p.TimecardPay, 2);
            var operation = Math.Round(p.OperationPosted, 2);
            var run = Math.Round(p.PayrollRunPosted, 2);
            return new PayReconciliation(p.PayPeriodID, PeopleFormat.Date(p.StartDate), PeopleFormat.Date(p.EndDate), timecard,
                salaried, operation, run, Math.Round(timecard + salaried - operation - run, 2));
        }).ToList();

        return new CompensationSummary(BuildBands(rows), BuildDepartments(rows),
            changes.Select(c => new PayChangeItem(c.BusinessEntityID, c.FullName ?? $"Employee {c.BusinessEntityID}",
                PeopleFormat.Date(c.RateChangeDate), c.Rate, c.PreviousRate)).ToList(),
            BuildEquity(rows, DateTime.UtcNow.Date), reconciliation);
    }

    internal static IReadOnlyList<PayBand> BuildBands(IReadOnlyList<CompensationRow> rows) =>
        rows.GroupBy(r => r.JobTitle ?? "(none)")
            .Select(g =>
            {
                var count = g.Count();
                var suppressed = PeoplePrivacy.Suppressed(count);
                var rates = g.Select(r => r.Rate).ToList();
                var frequency = g.GroupBy(r => r.PayFrequency).OrderByDescending(f => f.Count()).First().Key;
                return new PayBand(g.Key, count, suppressed ? null : rates.Min(), suppressed ? null : PeoplePrivacy.Median(rates),
                    suppressed ? null : rates.Max(), frequency, suppressed);
            })
            .OrderByDescending(b => b.Count).ThenBy(b => b.JobTitle)
            .ToList();

    internal static IReadOnlyList<DepartmentPay> BuildDepartments(IReadOnlyList<CompensationRow> rows) =>
        rows.GroupBy(r => r.Department ?? "(unassigned)")
            .Select(g =>
            {
                var suppressed = PeoplePrivacy.Suppressed(g.Count());
                return new DepartmentPay(g.Key, g.Count(), g.Count(r => !r.SalariedFlag), g.Count(r => r.SalariedFlag),
                    suppressed ? null : Math.Round(g.Sum(r => PeoplePrivacy.Annualise(r.Rate)), 2), suppressed);
            })
            .OrderBy(d => d.Department)
            .ToList();

    /// <summary>Median-rate equity by department, shift and tenure only (never gender, age or marital status).</summary>
    internal static IReadOnlyList<EquityGroup> BuildEquity(IReadOnlyList<CompensationRow> rows, DateTime today)
    {
        static IEnumerable<EquityGroup> Groups(string dimension, IEnumerable<IGrouping<string, CompensationRow>> groups) =>
            groups.Select(g =>
            {
                var suppressed = PeoplePrivacy.Suppressed(g.Count());
                return new EquityGroup(dimension, g.Key, g.Count(), suppressed ? null : PeoplePrivacy.Median(g.Select(r => r.Rate).ToList()),
                    suppressed);
            }).OrderBy(e => e.Group);

        return Groups("department", rows.GroupBy(r => r.Department ?? "(unassigned)"))
            .Concat(Groups("shift", rows.GroupBy(r => r.Shift ?? "(unassigned)")))
            .Concat(Groups("tenure", rows.GroupBy(r => TenureBand(r.HireDate, today))))
            .ToList();
    }

    internal static string TenureBand(DateTime hireDate, DateTime today)
    {
        var years = (today - hireDate.Date).TotalDays / 365.25;
        return years switch { < 2 => "0-2 years", < 5 => "2-5 years", < 10 => "5-10 years", _ => "10+ years" };
    }

    public async Task<IReadOnlyList<PayHistoryItem>?> GetPayHistoryAsync(int businessEntityId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var exists = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM HumanResources.Employee WHERE BusinessEntityID = @businessEntityId", new { businessEntityId },
            cancellationToken: ct));
        if (exists == 0) return null;
        var rows = await conn.QueryAsync<(DateTime RateChangeDate, decimal Rate, int PayFrequency)>(new CommandDefinition("""
            SELECT RateChangeDate, Rate, CAST(PayFrequency AS int) FROM HumanResources.EmployeePayHistory
            WHERE BusinessEntityID = @businessEntityId ORDER BY RateChangeDate DESC
            """, new { businessEntityId }, cancellationToken: ct));
        return rows.Select(r => new PayHistoryItem(PeopleFormat.Date(r.RateChangeDate), r.Rate, r.PayFrequency)).ToList();
    }

    /// <summary>Records a new rate (HumanResources.EmployeePayHistory row). Same-date change → 409.</summary>
    public async Task RecordPayChangeAsync(int businessEntityId, decimal rate, int payFrequency, DateTime effectiveDate, string? reason,
        string? proposalId, string user, CancellationToken ct = default)
    {
        if (rate is < 6.50m or > 200.00m)
            throw new PeopleValidationException("rate must be between 6.50 and 200.00.");
        if (payFrequency is not (1 or 2))
            throw new PeopleValidationException("payFrequency must be 1 or 2.");
        var note = reason?.Trim();
        if (string.IsNullOrEmpty(note) || note.Length > 400)
            throw new PeopleValidationException("reason is required (max 400 characters).");
        var today = DateTime.UtcNow.Date;
        if (effectiveDate.Date < today.AddDays(-30) || effectiveDate.Date > today.AddDays(90))
            throw new PeopleValidationException("effectiveDate must be within the last 30 days or the next 90 days.");

        await using var conn = await OpenAsync(ct);
        try
        {
            var inserted = await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO HumanResources.EmployeePayHistory (BusinessEntityID, RateChangeDate, Rate, PayFrequency, ModifiedDate)
                SELECT @businessEntityId, @effectiveDate, @rate, @payFrequency, GETDATE()
                WHERE EXISTS (SELECT 1 FROM HumanResources.Employee WHERE BusinessEntityID = @businessEntityId AND CurrentFlag = 1)
                """, new { businessEntityId, effectiveDate = effectiveDate.Date, rate, payFrequency = (byte)payFrequency },
                cancellationToken: ct));
            if (inserted == 0)
                throw new PeopleValidationException("Employee not found or not current.", notFound: true);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PeopleValidationException("A pay change already exists for that employee and date.", conflict: true);
        }
        Logger.LogInformation("[People] Pay change for {BusinessEntityId} effective {EffectiveDate:d} by {User} (proposal {ProposalId}): {Reason}",
            businessEntityId, effectiveDate, user, proposalId ?? "-", note);
        await PublishPeopleChangedAsync();
    }
}
