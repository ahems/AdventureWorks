using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record TimecardSummary(int Total, int Clean, int Exceptions, IReadOnlyDictionary<string, int> ByCode, int Approved, int Pending);

public sealed record TimecardPage(IReadOnlyList<TimecardDto> Items, string? NextCursor, TimecardSummary Summary);

public sealed record TimekeepingDailyResult(int Generated, int OpenExceptions, int PeriodsCreated, int PeriodsLocked);

internal sealed class GenerationCandidate
{
    public int BusinessEntityID { get; set; }
    public bool SalariedFlag { get; set; }
    public int ShiftID { get; set; }
    public int DepartmentID { get; set; }
    public int? LocationID { get; set; }
    public decimal Rate { get; set; }
    public decimal OperationPosted { get; set; }
    public DateTime? PreviousClockOut { get; set; }
}

/// <summary>Timecards: reads, decisions, bulk approval of clean cards and the daily generation job.</summary>
public class TimekeepingService : PeopleServiceBase
{
    public const int DefaultExceptionThreshold = 10;
    public const int RetentionDays = 120;
    public static readonly string[] Statuses = ["Open", "Submitted", "Approved", "Rejected", "Corrected"];

    public TimekeepingService(string connectionString, WebPubSubService? webPubSub, ILogger<TimekeepingService> logger)
        : base(connectionString, webPubSub, logger)
    {
    }

    // Raw string literals drop their final newline, so the filter starts on its own line.
    internal static readonly string ListSql = "SELECT TOP (@take) * FROM (" + PeopleSql.TimecardSelect + "\n" + """
        WHERE (@payPeriodId IS NULL OR t.PayPeriodID = @payPeriodId)
          AND (@status IS NULL OR t.Status = @status)
          AND (@departmentId IS NULL OR t.DepartmentID = @departmentId)
          AND (@exceptionMode IS NULL
               OR (@exceptionMode = 'any' AND t.ExceptionCodes IS NOT NULL)
               OR (@exceptionMode = 'none' AND t.ExceptionCodes IS NULL)
               OR (@exceptionMode = 'code' AND ',' + t.ExceptionCodes + ',' LIKE '%' + @code + '%'))
        ) q WHERE (@after IS NULL OR q.TimecardID < @after) ORDER BY q.TimecardID DESC
        """;

    public async Task<TimecardPage> ListAsync(int? payPeriodId, string? status, string? exception, int? departmentId,
        int first, long? after, CancellationToken ct = default)
    {
        if (status != null && !Statuses.Contains(status, StringComparer.OrdinalIgnoreCase))
            throw new PeopleValidationException($"status must be one of: {string.Join(", ", Statuses)}.");
        var exceptionFilter = exception?.Trim();
        if (exceptionFilter is { Length: > 0 } && exceptionFilter is not ("any" or "none")
            && !TimecardExceptionCodes.All.Contains(exceptionFilter, StringComparer.OrdinalIgnoreCase))
            throw new PeopleValidationException($"exception must be any, none or one of: {string.Join(", ", TimecardExceptionCodes.All)}.");
        first = Math.Clamp(first, 1, 500);

        await using var conn = await OpenAsync(ct);
        var parameters = new
        {
            payPeriodId, status, departmentId, after, take = first + 1,
            exceptionMode = string.IsNullOrEmpty(exceptionFilter) ? null : exceptionFilter is "any" or "none" ? exceptionFilter : "code",
            code = "," + exceptionFilter + ",",
        };
        var rows = (await conn.QueryAsync<TimecardRow>(new CommandDefinition(
            ListSql, parameters, cancellationToken: ct))).ToList();
        var summaryRows = await conn.QueryAsync<(string? ExceptionCodes, string Status)>(new CommandDefinition("""
            SELECT t.ExceptionCodes, t.Status FROM People.Timecard t
            WHERE (@payPeriodId IS NULL OR t.PayPeriodID = @payPeriodId)
              AND (@departmentId IS NULL OR t.DepartmentID = @departmentId)
            """, new { payPeriodId, departmentId }, cancellationToken: ct));

        var next = rows.Count > first ? rows[first - 1].TimecardID.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return new TimecardPage(rows.Take(first).Select(r => r.ToDto()).ToList(), next, Summarise(summaryRows));
    }

    internal static TimecardSummary Summarise(IEnumerable<(string? ExceptionCodes, string Status)> rows)
    {
        int total = 0, clean = 0, exceptions = 0, approved = 0, pending = 0;
        var byCode = TimecardExceptionCodes.All.ToDictionary(c => c, _ => 0);
        foreach (var (codes, status) in rows)
        {
            total++;
            var parsed = TimecardExceptionCodes.Parse(codes);
            if (parsed.Length == 0) clean++;
            else exceptions++;
            foreach (var code in parsed)
                byCode[code] = byCode.GetValueOrDefault(code) + 1;
            if (status == "Approved") approved++;
            else if (status is "Open" or "Submitted" or "Corrected") pending++;
        }
        return new TimecardSummary(total, clean, exceptions, byCode, approved, pending);
    }

    public async Task<IReadOnlyList<TimecardDto>> RecentForEmployeeAsync(int businessEntityId, int take = 10, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<TimecardRow>(new CommandDefinition(
            "SELECT TOP (@take) * FROM (" + PeopleSql.TimecardSelect + " WHERE t.BusinessEntityID = @businessEntityId) q ORDER BY q.WorkDate DESC",
            new { take, businessEntityId }, cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<TimecardDto> DecideAsync(long timecardId, string? decision, string? reason, DateTime? clockIn,
        DateTime? clockOut, int? breakMinutes, string user, CancellationToken ct = default)
    {
        var action = decision?.Trim().ToLowerInvariant();
        if (action is not ("approve" or "reject" or "correct"))
            throw new PeopleValidationException("decision must be approve, reject or correct.");
        var note = reason?.Trim();
        if (action != "approve" && string.IsNullOrEmpty(note))
            throw new PeopleValidationException("reason is required to reject or correct a timecard.");
        if (note is { Length: > 400 })
            throw new PeopleValidationException("reason is at most 400 characters.");

        await using var conn = await OpenAsync(ct);
        var card = await LoadAsync(conn, timecardId, ct)
            ?? throw new PeopleValidationException("Timecard not found.", notFound: true);
        await EnsureEditableAsync(conn, card, ct);

        if (action == "correct")
        {
            var newIn = clockIn ?? card.ClockIn;
            var newOut = clockOut ?? card.ClockOut;
            var newBreak = breakMinutes ?? card.BreakMinutes;
            if (newBreak is < 0 or > 240)
                throw new PeopleValidationException("breakMinutes must be between 0 and 240.");
            if (newIn is { } i && newOut is { } o && (o <= i || (o - i).TotalHours > 20))
                throw new PeopleValidationException("clockOut must be after clockIn and within 20 hours.");
            var shift = (await conn.QueryAsync<ShiftRow>(new CommandDefinition(PeopleSql.ShiftSelect + " WHERE ShiftID = @id",
                new { id = card.ShiftID }, cancellationToken: ct))).Single().Window;
            var context = await conn.QuerySingleAsync<(bool Salaried, DateTime? PreviousClockOut)>(new CommandDefinition("""
                SELECT CAST(e.SalariedFlag AS bit),
                       (SELECT MAX(p.ClockOut) FROM People.Timecard p WHERE p.BusinessEntityID = e.BusinessEntityID AND p.WorkDate < @workDate)
                FROM HumanResources.Employee e WHERE e.BusinessEntityID = @beid
                """, new { beid = card.BusinessEntityID, workDate = card.WorkDate }, cancellationToken: ct));
            var result = TimecardCalculator.Compute(new TimecardInput(card.WorkDate, shift, newIn, newOut, newBreak,
                card.OperationHours, context.PreviousClockOut, context.Salaried));
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE People.Timecard
                SET ClockIn = @newIn, ClockOut = @newOut, BreakMinutes = @newBreak, RegularHours = @regular,
                    OvertimeHours = @overtime, ExceptionCodes = @codes, Status = 'Corrected', DecidedBy = @user,
                    DecidedAt = SYSUTCDATETIME(), DecisionNote = @note, ModifiedDate = SYSUTCDATETIME()
                WHERE TimecardID = @timecardId
                """, new
            {
                timecardId, newIn, newOut, newBreak, regular = result.RegularHours, overtime = result.OvertimeHours,
                codes = TimecardExceptionCodes.Join(result.Exceptions), user = Actor(user), note,
            }, cancellationToken: ct));
        }
        else
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE People.Timecard
                SET Status = @status, DecidedBy = @user, DecidedAt = SYSUTCDATETIME(), DecisionNote = @note,
                    ModifiedDate = SYSUTCDATETIME()
                WHERE TimecardID = @timecardId
                """, new { timecardId, status = action == "approve" ? "Approved" : "Rejected", user = Actor(user), note },
                cancellationToken: ct));
        }

        Logger.LogInformation("[People] Timecard {TimecardId} {Decision} by {User}.", timecardId, action, user);
        await PublishPeopleChangedAsync();
        return (await LoadAsync(conn, timecardId, ct))!.ToDto();
    }

    /// <summary>
    /// Approves exception-free Open/Submitted timecards in an Open pay period (optionally only the
    /// given IDs). Used by people and by the AI HR Assistant in FullyAutonomous mode.
    /// </summary>
    public async Task<int> ApproveCleanAsync(int payPeriodId, IReadOnlyCollection<long>? timecardIds, string user,
        CancellationToken ct = default)
    {
        if (timecardIds is { Count: > 2000 })
            throw new PeopleValidationException("At most 2000 timecardIds per request.");
        await using var conn = await OpenAsync(ct);
        var period = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Status FROM People.PayPeriod WHERE PayPeriodID = @payPeriodId", new { payPeriodId }, cancellationToken: ct))
            ?? throw new PeopleValidationException("Pay period not found.", notFound: true);
        if (period != "Open")
            throw new PeopleValidationException($"Pay period is {period}.", conflict: true);

        var ids = timecardIds?.Distinct().ToArray();
        if (ids is { Length: 0 }) return 0;
        var sql = """
            UPDATE People.Timecard
            SET Status = 'Approved', DecidedBy = @user, DecidedAt = SYSUTCDATETIME(),
                DecisionNote = N'Approved as exception-free', ModifiedDate = SYSUTCDATETIME()
            WHERE PayPeriodID = @payPeriodId AND ExceptionCodes IS NULL AND Status IN ('Open', 'Submitted')
            """ + (ids == null ? "" : " AND TimecardID IN @ids");
        var approved = await conn.ExecuteAsync(new CommandDefinition(sql, new { payPeriodId, ids, user = Actor(user) },
            cancellationToken: ct, commandTimeout: 120));
        Logger.LogInformation("[People] {Count} clean timecard(s) approved in period {PayPeriodId} by {User}.", approved, payPeriodId, user);
        if (approved > 0)
            await PublishPeopleChangedAsync();
        return approved;
    }

    /// <summary>
    /// Daily job: rolls pay periods, generates the given day's timecards from the published roster
    /// (hourly) and standard weekdays (salaried), and returns the open-exception count.
    /// </summary>
    public async Task<TimekeepingDailyResult> RunDailyAsync(DateTime workDate, CancellationToken ct = default)
    {
        workDate = workDate.Date;
        await using var conn = await OpenAsync(ct);
        var (created, locked) = await RollPayPeriodsAsync(conn, DateTime.UtcNow.Date, ct);

        var payPeriodId = await conn.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
            "SELECT PayPeriodID FROM People.PayPeriod WHERE @workDate BETWEEN StartDate AND EndDate", new { workDate },
            cancellationToken: ct));
        var generated = 0;
        if (payPeriodId != null)
        {
            var shifts = (await conn.QueryAsync<ShiftRow>(new CommandDefinition(PeopleSql.ShiftSelect, cancellationToken: ct)))
                .ToDictionary(s => s.ShiftID, s => s.Window);
            var weekday = workDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            var candidates = await conn.QueryAsync<GenerationCandidate>(new CommandDefinition("""
                WITH c AS (
                    SELECT r.BusinessEntityID, CAST(0 AS bit) AS SalariedFlag, CAST(r.ShiftID AS int) AS ShiftID,
                           CAST(r.DepartmentID AS int) AS DepartmentID, CAST(r.LocationID AS int) AS LocationID
                    FROM People.RosterAssignment r
                    JOIN HumanResources.Employee e ON e.BusinessEntityID = r.BusinessEntityID
                    WHERE r.WorkDate = @workDate AND r.Status = 'Published' AND e.CurrentFlag = 1 AND e.SalariedFlag = 0
                    UNION ALL
                    SELECT a.BusinessEntityID, CAST(1 AS bit), CAST(a.ShiftID AS int), CAST(a.DepartmentID AS int), NULL
                    FROM People.vCurrentAssignment a
                    JOIN HumanResources.Employee e ON e.BusinessEntityID = a.BusinessEntityID
                    WHERE @weekday = 1 AND e.CurrentFlag = 1 AND e.SalariedFlag = 1
                )
                SELECT c.*, ISNULL(pay.Rate, 0) AS Rate,
                       ISNULL((SELECT -SUM(l.AmountUsd) FROM Finance.CashLedger l
                               WHERE l.Category = 'Payroll' AND l.SourceType <> 'PayrollRun' AND l.EmployeeID = c.BusinessEntityID
                                 AND l.OccurredAt >= @workDate AND l.OccurredAt < DATEADD(day, 1, @workDate)), 0) AS OperationPosted,
                       (SELECT MAX(p.ClockOut) FROM People.Timecard p WHERE p.BusinessEntityID = c.BusinessEntityID AND p.WorkDate < @workDate) AS PreviousClockOut
                FROM c
                OUTER APPLY (SELECT TOP 1 Rate FROM HumanResources.EmployeePayHistory h
                             WHERE h.BusinessEntityID = c.BusinessEntityID ORDER BY h.RateChangeDate DESC) pay
                WHERE NOT EXISTS (SELECT 1 FROM People.Timecard t WHERE t.BusinessEntityID = c.BusinessEntityID AND t.WorkDate = @workDate)
                  AND NOT EXISTS (SELECT 1 FROM People.TimeOffRequest o WHERE o.BusinessEntityID = c.BusinessEntityID
                                  AND o.Status = 'Approved' AND @workDate BETWEEN o.StartDate AND o.EndDate)
                """, new { workDate, weekday = weekday ? 1 : 0 }, cancellationToken: ct, commandTimeout: 120));

            foreach (var c in candidates)
            {
                var shift = shifts.TryGetValue(c.ShiftID, out var w) ? w : ShiftWindow.Defaults[1];
                var punches = SimulatedPunches.For(c.BusinessEntityID, workDate, shift, c.SalariedFlag);
                var operationHours = c.Rate > 0 ? Math.Round(c.OperationPosted / c.Rate, 2) : 0m;
                var result = TimecardCalculator.Compute(new TimecardInput(workDate, shift, punches.ClockIn, punches.ClockOut,
                    punches.BreakMinutes, operationHours, c.PreviousClockOut, c.SalariedFlag));
                generated += await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO People.Timecard (BusinessEntityID, WorkDate, ShiftID, DepartmentID, LocationID, ClockIn, ClockOut,
                        BreakMinutes, RegularHours, OvertimeHours, OperationHours, ExceptionCodes, Status, PayPeriodID, ModifiedDate)
                    SELECT @beid, @workDate, @shiftId, @departmentId, @locationId, @clockIn, @clockOut, @breakMinutes, @regular,
                           @overtime, @operationHours, @codes, 'Submitted', @payPeriodId, SYSUTCDATETIME()
                    WHERE NOT EXISTS (SELECT 1 FROM People.Timecard WHERE BusinessEntityID = @beid AND WorkDate = @workDate)
                    """, new
                {
                    beid = c.BusinessEntityID, workDate, shiftId = c.ShiftID, departmentId = c.DepartmentID, locationId = c.LocationID,
                    clockIn = punches.ClockIn, clockOut = punches.ClockOut, breakMinutes = punches.BreakMinutes,
                    regular = result.RegularHours, overtime = result.OvertimeHours, operationHours = Math.Min(operationHours, 9999m),
                    codes = TimecardExceptionCodes.Join(result.Exceptions), payPeriodId,
                }, cancellationToken: ct));
            }
        }

        var openExceptions = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM People.Timecard WHERE ExceptionCodes IS NOT NULL AND Status IN ('Open', 'Submitted')",
            cancellationToken: ct));
        if (generated > 0 || created > 0 || locked > 0)
            await PublishPeopleChangedAsync();
        Logger.LogInformation("[People] Daily timekeeping for {WorkDate:d}: {Generated} card(s), {Open} open exception(s), {Created} period(s) created, {Locked} locked.",
            workDate, generated, openExceptions, created, locked);
        return new TimekeepingDailyResult(generated, openExceptions, created, locked);
    }

    /// <summary>Keeps two future biweekly periods and locks Open periods that have ended.</summary>
    /// <summary>Days a finished period stays open for review, matching the seed (locked from the third day of the next period).</summary>
    public const int ReviewGraceDays = 3;

    /// <summary>Open periods that ended before this date are locked.</summary>
    internal static DateTime LockEndedBefore(DateTime today) => today.Date.AddDays(-ReviewGraceDays);

    private static async Task<(int Created, int Locked)> RollPayPeriodsAsync(SqlConnection conn, DateTime today, CancellationToken ct)
    {
        var created = 0;
        var latest = await conn.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition(
            "SELECT MAX(EndDate) FROM People.PayPeriod", cancellationToken: ct));
        if (latest is { } end)
        {
            while (end < today.AddDays(28) && created < 6)
            {
                created += await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO People.PayPeriod (StartDate, EndDate, Status)
                    SELECT @start, @finish, 'Open' WHERE NOT EXISTS (SELECT 1 FROM People.PayPeriod WHERE StartDate = @start)
                    """, new { start = end.AddDays(1), finish = end.AddDays(14) }, cancellationToken: ct));
                end = end.AddDays(14);
            }
        }
        var locked = await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE People.PayPeriod SET Status = 'Locked' WHERE Status = 'Open' AND EndDate < @lockBefore",
            new { lockBefore = LockEndedBefore(today) }, cancellationToken: ct));
        return (created, locked);
    }

    /// <summary>Deletes timecards older than the retention window in small batches.</summary>
    public async Task<int> PruneAsync(DateTime todayUtc, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var total = 0;
        for (var i = 0; i < 20; i++)
        {
            var deleted = await conn.ExecuteAsync(new CommandDefinition(
                "DELETE TOP (2000) FROM People.Timecard WHERE WorkDate < @cutoff",
                new { cutoff = todayUtc.Date.AddDays(-RetentionDays) }, cancellationToken: ct));
            total += deleted;
            if (deleted < 2000) break;
        }
        return total;
    }

    private static async Task<TimecardRow?> LoadAsync(SqlConnection conn, long timecardId, CancellationToken ct) =>
        await conn.QuerySingleOrDefaultAsync<TimecardRow>(new CommandDefinition(
            PeopleSql.TimecardSelect + " WHERE t.TimecardID = @timecardId", new { timecardId }, cancellationToken: ct));

    private static async Task EnsureEditableAsync(SqlConnection conn, TimecardRow card, CancellationToken ct)
    {
        var period = card.PayPeriodID is { } id
            ? await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT Status FROM People.PayPeriod WHERE PayPeriodID = @id", new { id }, cancellationToken: ct))
            : null;
        if (period is "Locked" or "Reconciled")
            throw new PeopleValidationException($"Pay period is {period}; timecards can no longer be changed.", conflict: true);
    }
}

/// <summary>Deterministic simulated punches for the daily timecard job (hash of employee and date, no RNG).</summary>
public static class SimulatedPunches
{
    public sealed record Punches(DateTime? ClockIn, DateTime? ClockOut, int BreakMinutes);

    public static int Bucket(int businessEntityId, DateTime workDate)
    {
        unchecked
        {
            var h = (uint)(businessEntityId * 2654435761u) ^ (uint)(workDate.Date.DayNumber() * 40503u);
            h ^= h >> 13;
            h *= 0x5bd1e995;
            h ^= h >> 15;
            return (int)(h % 100);
        }
    }

    public static Punches For(int businessEntityId, DateTime workDate, ShiftWindow shift, bool salaried)
    {
        if (salaried)
            return new Punches(workDate.Date.AddHours(8), workDate.Date.AddHours(16).AddMinutes(30), 30);
        var start = shift.StartOn(workDate);
        var end = shift.EndOn(workDate);
        var bucket = Bucket(businessEntityId, workDate);
        var jitter = TimeSpan.FromMinutes(bucket % 5 - 2);
        var clockIn = start + jitter;
        var clockOut = end + jitter + TimeSpan.FromMinutes(30);
        return bucket switch
        {
            0 => new Punches(null, null, 0),
            1 => new Punches(clockIn, null, 30),
            2 => new Punches(start.AddMinutes(25), clockOut, 30),
            3 => new Punches(clockIn, end.AddMinutes(-60), 30),
            >= 94 => new Punches(clockIn, clockOut.AddMinutes(90), 30),
            _ => new Punches(clockIn, clockOut, 30),
        };
    }

    private static int DayNumber(this DateTime date) => (int)(date.Ticks / TimeSpan.TicksPerDay);
}
