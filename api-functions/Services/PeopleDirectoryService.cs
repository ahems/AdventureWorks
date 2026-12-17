using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record DepartmentHeadcount(int DepartmentId, string Name, string GroupName, int Headcount);

public sealed record PayPeriodInfo(int PayPeriodId, string StartDate, string EndDate, string Status);

public sealed record PeopleOverview(
    int Headcount, int Hourly, int Salaried, IReadOnlyList<DepartmentHeadcount> Departments, int OpenExceptions,
    int PendingTimeOff, int UncoveredShiftsNext7, PayPeriodInfo? CurrentPayPeriod, IReadOnlyList<PayPeriodInfo> PayPeriods);

public sealed record OrgChartNode(int BusinessEntityId, string FullName, string? JobTitle, string? Department, int? ManagerId,
    int? OrganizationLevel, int DirectReports);

public sealed record DepartmentShiftHeadcount(int ShiftId, string Name, int Headcount);

public sealed record DepartmentInfo(int DepartmentId, string Name, string GroupName, IReadOnlyList<DepartmentShiftHeadcount> Shifts);

public sealed record ShiftInfo(int ShiftId, string Name, string StartTime, string EndTime);

public sealed record DepartmentsResult(IReadOnlyList<DepartmentInfo> Departments, IReadOnlyList<ShiftInfo> Shifts);

internal sealed class DepartmentShiftRow
{
    public int DepartmentID { get; set; }
    public string Name { get; set; } = "";
    public string GroupName { get; set; } = "";
    public int? ShiftID { get; set; }
    public string? Shift { get; set; }
    public int Headcount { get; set; }
}

internal sealed class PayPeriodRow
{
    public int PayPeriodID { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Status { get; set; } = "";

    public PayPeriodInfo ToInfo() => new(PayPeriodID, PeopleFormat.Date(StartDate), PeopleFormat.Date(EndDate), Status);
}

internal sealed class SensitiveRow
{
    public string? NationalIDNumber { get; set; }
    public DateTime BirthDate { get; set; }
    public string? MaritalStatus { get; set; }
    public string? Gender { get; set; }
    public int VacationHours { get; set; }
    public int SickLeaveHours { get; set; }
}

internal sealed class PayRow
{
    public DateTime RateChangeDate { get; set; }
    public decimal Rate { get; set; }
    public int PayFrequency { get; set; }
}

/// <summary>Employee directory, profiles, org chart, departments and transfers.</summary>
public class PeopleDirectoryService : PeopleServiceBase
{
    public const int MaxOrgChartNodes = 300;
    private readonly StaffingCoverageService? _coverage;

    public PeopleDirectoryService(string connectionString, WebPubSubService? webPubSub, StaffingCoverageService? coverage,
        ILogger<PeopleDirectoryService> logger)
        : base(connectionString, webPubSub, logger)
    {
        _coverage = coverage;
    }

    public async Task<PeopleOverview> GetOverviewAsync(CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT COUNT(*) AS Headcount,
                   SUM(CASE WHEN SalariedFlag = 0 THEN 1 ELSE 0 END) AS Hourly,
                   SUM(CASE WHEN SalariedFlag = 1 THEN 1 ELSE 0 END) AS Salaried
            FROM HumanResources.vEmployeeDirectory WHERE CurrentFlag = 1;

            SELECT CAST(d.DepartmentID AS int) AS DepartmentId, d.Name, d.GroupName, COUNT(v.BusinessEntityID) AS Headcount
            FROM HumanResources.Department d
            LEFT JOIN HumanResources.vEmployeeDirectory v ON v.DepartmentID = d.DepartmentID AND v.CurrentFlag = 1
            GROUP BY d.DepartmentID, d.Name, d.GroupName
            ORDER BY d.Name;

            SELECT COUNT(*) FROM People.Timecard WHERE ExceptionCodes IS NOT NULL AND Status IN ('Open', 'Submitted');
            SELECT COUNT(*) FROM People.TimeOffRequest WHERE Status = 'Pending';
            SELECT TOP 1 PayPeriodID, StartDate, EndDate, Status FROM People.PayPeriod
            WHERE @today BETWEEN StartDate AND EndDate;
            SELECT PayPeriodID, StartDate, EndDate, Status FROM People.PayPeriod ORDER BY StartDate DESC;
            """, new { today }, cancellationToken: ct));

        var totals = await grid.ReadSingleAsync<(int Headcount, int? Hourly, int? Salaried)>();
        var departments = (await grid.ReadAsync<DepartmentHeadcount>()).ToList();
        var openExceptions = await grid.ReadSingleAsync<int>();
        var pendingTimeOff = await grid.ReadSingleAsync<int>();
        var period = await grid.ReadSingleOrDefaultAsync<PayPeriodRow>();
        var payPeriods = (await grid.ReadAsync<PayPeriodRow>()).Select(p => p.ToInfo()).ToList();

        var uncovered = 0;
        if (_coverage != null)
            uncovered = (await _coverage.GetCoverageAsync(today, today.AddDays(6), ct)).Gaps;

        return new PeopleOverview(totals.Headcount, totals.Hourly ?? 0, totals.Salaried ?? 0, departments, openExceptions,
            pendingTimeOff, uncovered,
            period?.ToInfo(), payPeriods);
    }

    public async Task<EmployeePage> SearchAsync(string? search, int? departmentId, int? shiftId, string? type, bool? current,
        int first, int? after, CancellationToken ct = default)
    {
        if (type is not (null or "" or "hourly" or "salaried"))
            throw new PeopleValidationException("type must be hourly or salaried.");
        if (search is { Length: > 100 })
            throw new PeopleValidationException("search is at most 100 characters.");
        first = Math.Clamp(first, 1, 200);
        var salaried = type switch { "hourly" => (bool?)false, "salaried" => true, _ => null };
        var term = string.IsNullOrWhiteSpace(search) ? null : "%" + EscapeLike(search.Trim()) + "%";

        await using var conn = await OpenAsync(ct);
        var rows = (await conn.QueryAsync<EmployeeRow>(new CommandDefinition("SELECT TOP (@take) * FROM (" + PeopleSql.EmployeeSelect + """
            ) q
            WHERE (@term IS NULL OR q.FullName LIKE @term ESCAPE '\' OR q.JobTitle LIKE @term ESCAPE '\' OR q.Department LIKE @term ESCAPE '\')
              AND (@departmentId IS NULL OR q.DepartmentID = @departmentId)
              AND (@shiftId IS NULL OR q.ShiftID = @shiftId)
              AND (@salaried IS NULL OR q.SalariedFlag = @salaried)
              AND (@current IS NULL OR q.CurrentFlag = @current)
              AND (@after IS NULL OR q.BusinessEntityID > @after)
            ORDER BY q.BusinessEntityID
            """, new { take = first + 1, term, departmentId, shiftId, salaried, current, after }, cancellationToken: ct))).ToList();

        var next = rows.Count > first ? rows[first - 1].BusinessEntityID.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return new EmployeePage(rows.Take(first).Select(r => r.ToDto()).ToList(), next);
    }

    /// <summary>
    /// Employee profile. <paramref name="includePay"/> (people.pay.read) adds the current rate;
    /// <paramref name="includeSensitive"/> (people.write) adds the masked national ID and demographics.
    /// </summary>
    public async Task<EmployeeProfile?> GetProfileAsync(int businessEntityId, bool includePay, bool includeSensitive,
        CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition(PeopleSql.EmployeeSelect + """
             WHERE BusinessEntityID = @id;

            SELECT FullName FROM HumanResources.vEmployeeDirectory
            WHERE BusinessEntityID = (SELECT ManagerID FROM HumanResources.vEmployeeDirectory WHERE BusinessEntityID = @id);

            SELECT COUNT(*) FROM HumanResources.vEmployeeDirectory WHERE ManagerID = @id AND CurrentFlag = 1;

            SELECT CASE WHEN @sensitive = 1 THEN NationalIDNumber END AS NationalIDNumber, BirthDate,
                   CASE WHEN @sensitive = 1 THEN MaritalStatus END AS MaritalStatus,
                   CASE WHEN @sensitive = 1 THEN Gender END AS Gender,
                   CAST(VacationHours AS int) AS VacationHours, CAST(SickLeaveHours AS int) AS SickLeaveHours
            FROM HumanResources.Employee WHERE BusinessEntityID = @id;

            SELECT CAST(h.DepartmentID AS int) AS DepartmentId, d.Name AS Department, CAST(h.ShiftID AS int) AS ShiftId,
                   s.Name AS Shift, h.StartDate, h.EndDate
            FROM HumanResources.EmployeeDepartmentHistory h
            JOIN HumanResources.Department d ON d.DepartmentID = h.DepartmentID
            JOIN HumanResources.Shift s ON s.ShiftID = h.ShiftID
            WHERE h.BusinessEntityID = @id ORDER BY h.StartDate DESC;

            SELECT CAST(q.LocationID AS int) AS LocationId, l.Name AS LocationName, CAST(q.Level AS int) AS Level
            FROM People.EmployeeQualification q JOIN Production.Location l ON l.LocationID = q.LocationID
            WHERE q.BusinessEntityID = @id ORDER BY q.Level DESC, q.LocationID;

            SELECT TOP 10 * FROM (
            """ + PeopleSql.TimecardSelect + """
             WHERE t.BusinessEntityID = @id) tc ORDER BY tc.WorkDate DESC;

            """ + PeopleSql.RosterSelect + """
             WHERE r.BusinessEntityID = @id AND r.Status <> 'Cancelled' AND r.WorkDate BETWEEN @today AND DATEADD(day, 13, @today)
            ORDER BY r.WorkDate;

            SELECT TOP 1 RateChangeDate, Rate, CAST(PayFrequency AS int) AS PayFrequency
            FROM HumanResources.EmployeePayHistory WHERE @pay = 1 AND BusinessEntityID = @id ORDER BY RateChangeDate DESC;
            """, new { id = businessEntityId, today, sensitive = includeSensitive ? 1 : 0, pay = includePay ? 1 : 0 },
            cancellationToken: ct));

        var employee = await grid.ReadSingleOrDefaultAsync<EmployeeRow>();
        if (employee == null) return null;
        var managerName = await grid.ReadSingleOrDefaultAsync<string>();
        var directReports = await grid.ReadSingleAsync<int>();
        var sensitive = await grid.ReadSingleOrDefaultAsync<SensitiveRow>();
        var history = (await grid.ReadAsync<(int DepartmentId, string Department, int ShiftId, string Shift, DateTime StartDate, DateTime? EndDate)>())
            .Select(h => new EmployeeHistoryItem(h.DepartmentId, h.Department, h.ShiftId, h.Shift, PeopleFormat.Date(h.StartDate),
                PeopleFormat.Date(h.EndDate))).ToList();
        var qualifications = (await grid.ReadAsync<QualificationItem>()).ToList();
        var timecards = (await grid.ReadAsync<TimecardRow>()).Select(t => t.ToDto()).ToList();
        var roster = (await grid.ReadAsync<RosterRow>()).Select(r => r.ToDto()).ToList();
        var pay = await grid.ReadSingleOrDefaultAsync<PayRow>();

        return BuildProfile(employee.ToDto(), managerName, directReports, sensitive, history, qualifications, timecards, roster,
            includePay ? pay : null, includeSensitive);
    }

    /// <summary>Pure profile assembly; enforces the pay / sensitive gates and national-ID masking.</summary>
    internal static EmployeeProfile BuildProfile(EmployeeSummary s, string? managerName, int directReports, SensitiveRow? sensitive,
        IReadOnlyList<EmployeeHistoryItem> history, IReadOnlyList<QualificationItem> qualifications,
        IReadOnlyList<TimecardDto> timecards, IReadOnlyList<RosterAssignmentDto> roster, PayRow? pay, bool includeSensitive)
    {
        var sensitiveBlock = includeSensitive && sensitive != null
            ? new EmployeeSensitive(PeoplePrivacy.MaskNationalId(sensitive.NationalIDNumber), PeopleFormat.Date(sensitive.BirthDate),
                sensitive.MaritalStatus?.Trim() ?? "", sensitive.Gender?.Trim() ?? "")
            : null;
        var payBlock = pay != null ? new EmployeePay(pay.Rate, pay.PayFrequency, PeopleFormat.Date(pay.RateChangeDate)) : null;
        return new EmployeeProfile(s.BusinessEntityId, s.FullName, s.JobTitle, s.DepartmentId, s.Department, s.ShiftId, s.Shift,
            s.HireDate, s.Salaried, s.Current, s.ManagerId, s.OrganizationLevel, s.Email, managerName, directReports,
            sensitive?.VacationHours ?? 0, sensitive?.SickLeaveHours ?? 0, history, qualifications, timecards, roster,
            payBlock, sensitiveBlock);
    }

    public async Task<IReadOnlyList<OrgChartNode>> GetOrgChartAsync(int? rootId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var rows = (await conn.QueryAsync<EmployeeRow>(new CommandDefinition(
            PeopleSql.EmployeeSelect + " WHERE CurrentFlag = 1", cancellationToken: ct))).ToList();
        return BuildOrgChart(rows.Select(r => r.ToDto()).ToList(), rootId);
    }

    internal static IReadOnlyList<OrgChartNode> BuildOrgChart(IReadOnlyList<EmployeeSummary> employees, int? rootId)
    {
        var reports = employees.Where(e => e.ManagerId != null).ToLookup(e => e.ManagerId!.Value);
        IEnumerable<EmployeeSummary> scope = employees;
        if (rootId is { } root)
        {
            var included = new List<EmployeeSummary>();
            var queue = new Queue<EmployeeSummary>(employees.Where(e => e.BusinessEntityId == root));
            while (queue.Count > 0 && included.Count < MaxOrgChartNodes)
            {
                var next = queue.Dequeue();
                included.Add(next);
                foreach (var child in reports[next.BusinessEntityId]) queue.Enqueue(child);
            }
            scope = included;
        }
        return scope
            .OrderBy(e => e.OrganizationLevel ?? 0).ThenBy(e => e.FullName)
            .Take(MaxOrgChartNodes)
            .Select(e => new OrgChartNode(e.BusinessEntityId, e.FullName, e.JobTitle, e.Department, e.ManagerId,
                e.OrganizationLevel, reports[e.BusinessEntityId].Count()))
            .ToList();
    }

    public async Task<DepartmentsResult> GetDepartmentsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT CAST(d.DepartmentID AS int) AS DepartmentID, d.Name, d.GroupName, CAST(v.ShiftID AS int) AS ShiftID, v.Shift,
                   COUNT(v.BusinessEntityID) AS Headcount
            FROM HumanResources.Department d
            LEFT JOIN HumanResources.vEmployeeDirectory v ON v.DepartmentID = d.DepartmentID AND v.CurrentFlag = 1
            GROUP BY d.DepartmentID, d.Name, d.GroupName, v.ShiftID, v.Shift
            ORDER BY d.Name, v.ShiftID;
            """ + PeopleSql.ShiftSelect + " ORDER BY ShiftID;", cancellationToken: ct));
        var rows = (await grid.ReadAsync<DepartmentShiftRow>()).ToList();
        var shifts = (await grid.ReadAsync<ShiftRow>()).ToList();
        var departments = rows.GroupBy(r => (r.DepartmentID, r.Name, r.GroupName))
            .Select(g => new DepartmentInfo(g.Key.DepartmentID, g.Key.Name, g.Key.GroupName,
                g.Where(r => r.ShiftID != null).Select(r => new DepartmentShiftHeadcount(r.ShiftID!.Value, r.Shift ?? "", r.Headcount)).ToList()))
            .ToList();
        return new DepartmentsResult(departments,
            shifts.Select(s => new ShiftInfo(s.ShiftID, s.Name, PeopleFormat.Time(s.StartTime), PeopleFormat.Time(s.EndTime))).ToList());
    }

    /// <summary>Transfers an employee to a department/shift via People.usp_TransferEmployee.</summary>
    public async Task TransferAsync(int businessEntityId, int departmentId, int shiftId, DateTime startDate, string? reason, string user,
        CancellationToken ct = default)
    {
        var note = reason?.Trim();
        if (string.IsNullOrEmpty(note) || note.Length > 400)
            throw new PeopleValidationException("reason is required (max 400 characters).");
        if (startDate.Date < DateTime.UtcNow.Date.AddDays(-30) || startDate.Date > DateTime.UtcNow.Date.AddDays(180))
            throw new PeopleValidationException("startDate must be within the last 30 days or the next 180 days.");

        await using var conn = await OpenAsync(ct);
        try
        {
            await conn.ExecuteAsync(new CommandDefinition("People.usp_TransferEmployee",
                new { BusinessEntityID = businessEntityId, DepartmentID = (short)departmentId, ShiftID = (byte)shiftId,
                      StartDate = startDate.Date, ChangedBy = Actor(user) },
                commandType: System.Data.CommandType.StoredProcedure, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            throw new PeopleValidationException("Unknown employee, department or shift.");
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PeopleValidationException("The employee already has an assignment starting on that date.", conflict: true);
        }
        catch (SqlException ex) when (ex.Number == 51210)
        {
            throw new PeopleValidationException(ex.Message, notFound: ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        }
        catch (SqlException ex) when (ex.Number is 51211 or 51212)
        {
            throw new PeopleValidationException(ex.Message, conflict: true);
        }
        Logger.LogInformation("[People] Employee {BusinessEntityId} transferred to department {DepartmentId} shift {ShiftId} by {User}: {Reason}",
            businessEntityId, departmentId, shiftId, user, note);
        await PublishPeopleChangedAsync();
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
}
