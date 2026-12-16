using System.Globalization;

namespace api_functions.Services;

/// <summary>
/// Queues an AI HR Assistant run. The default registration is a no-op; the People agent
/// workstream registers the real implementation (config, cool-down and daily-cap checks).
/// </summary>
public interface IPeopleAgentEnqueuer
{
    Task EnqueueAsync(string trigger, string reason, int? locationId, CancellationToken ct);
}

public sealed class NoOpPeopleAgentEnqueuer : IPeopleAgentEnqueuer
{
    public Task EnqueueAsync(string trigger, string reason, int? locationId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Validation failure for a People write (HTTP 400, or 409 for conflicts).</summary>
public sealed class PeopleValidationException(string message, IReadOnlyList<string>? reasons = null, bool conflict = false, bool notFound = false)
    : InvalidOperationException(message)
{
    public IReadOnlyList<string> Reasons { get; } = reasons ?? [];
    public bool Conflict { get; } = conflict;
    public bool NotFound { get; } = notFound;
}

internal static class PeopleFormat
{
    public static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string? Date(DateTime? value) => value is { } v ? Date(v) : null;

    public static string Time(TimeSpan value) => value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    public static DateTime? ParseDate(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? d.Date
            : null;
}

// ── Response DTOs (serialised camelCase) ────────────────────────────────────

public sealed record EmployeeSummary(
    int BusinessEntityId, string FullName, string? JobTitle, int? DepartmentId, string? Department,
    int? ShiftId, string? Shift, string HireDate, bool Salaried, bool Current, int? ManagerId,
    int? OrganizationLevel, string? Email);

public sealed record EmployeePage(IReadOnlyList<EmployeeSummary> Items, string? NextCursor);

public sealed record EmployeeHistoryItem(int DepartmentId, string Department, int ShiftId, string Shift, string StartDate, string? EndDate);

public sealed record QualificationItem(int LocationId, string LocationName, int Level);

public sealed record EmployeePay(decimal CurrentRate, int PayFrequency, string RateChangeDate);

public sealed record EmployeeSensitive(string NationalIdMasked, string BirthDate, string MaritalStatus, string Gender);

public sealed record EmployeeProfile(
    int BusinessEntityId, string FullName, string? JobTitle, int? DepartmentId, string? Department,
    int? ShiftId, string? Shift, string HireDate, bool Salaried, bool Current, int? ManagerId,
    int? OrganizationLevel, string? Email, string? ManagerName, int DirectReports, int VacationHours,
    int SickLeaveHours, IReadOnlyList<EmployeeHistoryItem> History, IReadOnlyList<QualificationItem> Qualifications,
    IReadOnlyList<TimecardDto> RecentTimecards, IReadOnlyList<RosterAssignmentDto> UpcomingRoster,
    EmployeePay? Pay, EmployeeSensitive? Sensitive);

public sealed record TimecardDto(
    long TimecardId, int BusinessEntityId, string FullName, string WorkDate, int ShiftId, string? Shift,
    int DepartmentId, string? Department, int? LocationId, string? LocationName, DateTime? ClockIn, DateTime? ClockOut,
    int BreakMinutes, decimal RegularHours, decimal OvertimeHours, decimal OperationHours, IReadOnlyList<string> Exceptions,
    string Status, string? DecidedBy, DateTime? DecidedAt, string? DecisionNote);

public sealed record RosterAssignmentDto(
    long RosterId, string WorkDate, int ShiftId, string? Shift, int DepartmentId, string? Department,
    int? LocationId, string? LocationName, int BusinessEntityId, string FullName, string Status, string Source,
    string? AgentRunId, string? ProposalId);

public sealed record TimeOffDto(
    int RequestId, int BusinessEntityId, string FullName, string? Department, string Type, string StartDate,
    string EndDate, decimal Hours, string Status, DateTime? RequestedAt, string? DecidedBy, DateTime? DecidedAt,
    string? Note, decimal? BalanceAfter, int RosterConflicts);

// ── Dapper row classes (SQL CASTs small integer columns to int) ─────────────

internal sealed class EmployeeRow
{
    public int BusinessEntityID { get; set; }
    public string FullName { get; set; } = "";
    public string? JobTitle { get; set; }
    public int? DepartmentID { get; set; }
    public string? Department { get; set; }
    public int? ShiftID { get; set; }
    public string? Shift { get; set; }
    public DateTime HireDate { get; set; }
    public bool SalariedFlag { get; set; }
    public bool CurrentFlag { get; set; }
    public int? ManagerID { get; set; }
    public int? OrganizationLevel { get; set; }
    public string? EmailAddress { get; set; }

    public EmployeeSummary ToDto() => new(BusinessEntityID, FullName, JobTitle, DepartmentID, Department, ShiftID, Shift,
        PeopleFormat.Date(HireDate), SalariedFlag, CurrentFlag, ManagerID, OrganizationLevel, EmailAddress);
}

internal sealed class TimecardRow
{
    public long TimecardID { get; set; }
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public DateTime WorkDate { get; set; }
    public int ShiftID { get; set; }
    public string? Shift { get; set; }
    public int DepartmentID { get; set; }
    public string? Department { get; set; }
    public int? LocationID { get; set; }
    public string? LocationName { get; set; }
    public DateTime? ClockIn { get; set; }
    public DateTime? ClockOut { get; set; }
    public int BreakMinutes { get; set; }
    public decimal RegularHours { get; set; }
    public decimal OvertimeHours { get; set; }
    public decimal OperationHours { get; set; }
    public string? ExceptionCodes { get; set; }
    public string Status { get; set; } = "";
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
    public int? PayPeriodID { get; set; }

    public TimecardDto ToDto() => new(TimecardID, BusinessEntityID, FullName ?? $"Employee {BusinessEntityID}",
        PeopleFormat.Date(WorkDate), ShiftID, Shift, DepartmentID, Department, LocationID, LocationName, ClockIn, ClockOut,
        BreakMinutes, RegularHours, OvertimeHours, OperationHours, TimecardExceptionCodes.Parse(ExceptionCodes), Status,
        DecidedBy, DecidedAt, DecisionNote);
}

internal sealed class RosterRow
{
    public long RosterID { get; set; }
    public DateTime WorkDate { get; set; }
    public int ShiftID { get; set; }
    public string? Shift { get; set; }
    public int DepartmentID { get; set; }
    public string? Department { get; set; }
    public int? LocationID { get; set; }
    public string? LocationName { get; set; }
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public string Status { get; set; } = "";
    public string Source { get; set; } = "";
    public string? AgentRunID { get; set; }
    public string? ProposalID { get; set; }

    public RosterAssignmentDto ToDto() => new(RosterID, PeopleFormat.Date(WorkDate), ShiftID, Shift, DepartmentID,
        Department, LocationID, LocationName, BusinessEntityID, FullName ?? $"Employee {BusinessEntityID}", Status, Source,
        AgentRunID, ProposalID);
}

internal sealed class ShiftRow
{
    public int ShiftID { get; set; }
    public string Name { get; set; } = "";
    public TimeSpan StartTime { get; set; }
    public TimeSpan EndTime { get; set; }

    public ShiftWindow Window => new(ShiftID, StartTime, EndTime);
}

/// <summary>Shared SQL fragments for People reads.</summary>
internal static class PeopleSql
{
    public const string TimecardSelect = """
        SELECT t.TimecardID, t.BusinessEntityID, d.FullName, t.WorkDate, CAST(t.ShiftID AS int) AS ShiftID, s.Name AS Shift,
               CAST(t.DepartmentID AS int) AS DepartmentID, dep.Name AS Department, CAST(t.LocationID AS int) AS LocationID,
               l.Name AS LocationName, t.ClockIn, t.ClockOut, CAST(t.BreakMinutes AS int) AS BreakMinutes,
               t.RegularHours, t.OvertimeHours, t.OperationHours, t.ExceptionCodes, t.Status, t.DecidedBy, t.DecidedAt,
               t.DecisionNote, t.PayPeriodID
        FROM People.Timecard t
        LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = t.BusinessEntityID
        LEFT JOIN HumanResources.Shift s ON s.ShiftID = t.ShiftID
        LEFT JOIN HumanResources.Department dep ON dep.DepartmentID = t.DepartmentID
        LEFT JOIN Production.Location l ON l.LocationID = t.LocationID
        """;

    public const string RosterSelect = """
        SELECT r.RosterID, r.WorkDate, CAST(r.ShiftID AS int) AS ShiftID, s.Name AS Shift,
               CAST(r.DepartmentID AS int) AS DepartmentID, dep.Name AS Department, CAST(r.LocationID AS int) AS LocationID,
               l.Name AS LocationName, r.BusinessEntityID, d.FullName, r.Status, r.Source, r.AgentRunID, r.ProposalID
        FROM People.RosterAssignment r
        LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = r.BusinessEntityID
        LEFT JOIN HumanResources.Shift s ON s.ShiftID = r.ShiftID
        LEFT JOIN HumanResources.Department dep ON dep.DepartmentID = r.DepartmentID
        LEFT JOIN Production.Location l ON l.LocationID = r.LocationID
        """;

    public const string EmployeeSelect = """
        SELECT BusinessEntityID, FullName, JobTitle, CAST(DepartmentID AS int) AS DepartmentID, Department,
               CAST(ShiftID AS int) AS ShiftID, Shift, HireDate, CAST(SalariedFlag AS bit) AS SalariedFlag,
               CAST(CurrentFlag AS bit) AS CurrentFlag, ManagerID, CAST(OrganizationLevel AS int) AS OrganizationLevel, EmailAddress
        FROM HumanResources.vEmployeeDirectory
        """;

    public const string ShiftSelect =
        "SELECT CAST(ShiftID AS int) AS ShiftID, Name, StartTime, EndTime FROM HumanResources.Shift";
}
