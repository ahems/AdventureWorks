using System.Collections.Concurrent;
using Dapper;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record CoverageCell(
    string WorkDate, int DepartmentId, string? Department, int? LocationId, string? LocationName, int ShiftId,
    string? Shift, int Required, int Rostered, int Draft, int Available, int OnLeave, string Status);

public sealed record CoverageResult(string From, string To, IReadOnlyList<CoverageCell> Cells, int Gaps);

public sealed record StaffingCandidate(
    int BusinessEntityId, string FullName, int? QualificationLevel, int? CurrentShiftId, decimal WeekHours,
    int ConsecutiveDays, bool RestOk, bool OnLeave, bool AlreadyRostered, bool Eligible, IReadOnlyList<string> Reasons);

internal sealed class StaffingRuleRow
{
    public int DepartmentID { get; set; }
    public string? Department { get; set; }
    public int? LocationID { get; set; }
    public string? LocationName { get; set; }
    public int ShiftID { get; set; }
    public string? Shift { get; set; }
    public int MinHeadcount { get; set; }
    public decimal HoursPerOperator { get; set; }
}

internal sealed class DemandRow
{
    public DateTime WorkDate { get; set; }
    public int LocationID { get; set; }
    public decimal DemandHours { get; set; }
}

internal sealed class RosterCountRow
{
    public DateTime WorkDate { get; set; }
    public int DepartmentID { get; set; }
    public int? LocationID { get; set; }
    public int ShiftID { get; set; }
    public string Status { get; set; } = "";
    public int Count { get; set; }
}

internal sealed class PoolRow
{
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public int DepartmentID { get; set; }
    public int ShiftID { get; set; }
}

internal sealed class QualificationRow
{
    public int BusinessEntityID { get; set; }
    public int LocationID { get; set; }
    public int Level { get; set; }
}

internal sealed class LeaveRow
{
    public int BusinessEntityID { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
}

internal sealed class EmployeeSlotRow
{
    public int BusinessEntityID { get; set; }
    public DateTime WorkDate { get; set; }
    public int ShiftID { get; set; }
    public long RosterID { get; set; }
}

/// <summary>
/// Staffing coverage: required headcount from <c>People.StaffingRule</c> and work-order demand
/// (<c>People.vStaffingDemand</c>) against Draft/Published roster rows, plus qualified candidates.
/// </summary>
public class StaffingCoverageService : PeopleServiceBase
{
    public const int MaxRangeDays = 31;
    private static readonly ConcurrentDictionary<string, DateTime> KnownGaps = new();

    public StaffingCoverageService(string connectionString, ILogger<StaffingCoverageService> logger)
        : base(connectionString, null, logger)
    {
    }

    public virtual async Task<CoverageResult> GetCoverageAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        from = from.Date;
        to = to.Date;
        if (to < from) (from, to) = (to, from);
        if ((to - from).TotalDays >= MaxRangeDays) to = from.AddDays(MaxRangeDays - 1);

        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT CAST(r.DepartmentID AS int) AS DepartmentID, d.Name AS Department, CAST(r.LocationID AS int) AS LocationID,
                   l.Name AS LocationName, CAST(r.ShiftID AS int) AS ShiftID, s.Name AS Shift,
                   CAST(r.MinHeadcount AS int) AS MinHeadcount, r.HoursPerOperator
            FROM People.StaffingRule r
            JOIN HumanResources.Department d ON d.DepartmentID = r.DepartmentID
            JOIN HumanResources.Shift s ON s.ShiftID = r.ShiftID
            LEFT JOIN Production.Location l ON l.LocationID = r.LocationID;

            SELECT WorkDate, CAST(LocationID AS int) AS LocationID, CAST(DemandHours AS decimal(12,2)) AS DemandHours
            FROM People.vStaffingDemand WHERE WorkDate BETWEEN @from AND @to;

            SELECT WorkDate, CAST(DepartmentID AS int) AS DepartmentID, CAST(LocationID AS int) AS LocationID,
                   CAST(ShiftID AS int) AS ShiftID, Status, COUNT(*) AS [Count]
            FROM People.RosterAssignment
            WHERE WorkDate BETWEEN @from AND @to AND Status IN ('Draft', 'Published')
            GROUP BY WorkDate, DepartmentID, LocationID, ShiftID, Status;

            SELECT a.BusinessEntityID, CAST(a.DepartmentID AS int) AS DepartmentID, CAST(a.ShiftID AS int) AS ShiftID
            FROM People.vCurrentAssignment a
            JOIN HumanResources.Employee e ON e.BusinessEntityID = a.BusinessEntityID
            WHERE e.CurrentFlag = 1 AND e.SalariedFlag = 0;

            SELECT BusinessEntityID, CAST(LocationID AS int) AS LocationID, CAST(Level AS int) AS Level
            FROM People.EmployeeQualification;

            SELECT BusinessEntityID, StartDate, EndDate FROM People.TimeOffRequest
            WHERE Status = 'Approved' AND StartDate <= @to AND EndDate >= @from;

            SELECT BusinessEntityID, WorkDate, CAST(ShiftID AS int) AS ShiftID, RosterID FROM People.RosterAssignment
            WHERE WorkDate BETWEEN @from AND @to AND Status IN ('Draft', 'Published');
            """, new { from, to }, cancellationToken: ct));

        var rules = (await grid.ReadAsync<StaffingRuleRow>()).ToList();
        var demand = (await grid.ReadAsync<DemandRow>()).ToList();
        var counts = (await grid.ReadAsync<RosterCountRow>()).ToList();
        var pool = (await grid.ReadAsync<PoolRow>()).ToList();
        var qualifications = (await grid.ReadAsync<QualificationRow>()).ToList();
        var leave = (await grid.ReadAsync<LeaveRow>()).ToList();
        var rostered = (await grid.ReadAsync<EmployeeSlotRow>()).ToList();

        var cells = BuildCells(from, to, rules, demand, counts, pool, qualifications, leave, rostered);
        return new CoverageResult(PeopleFormat.Date(from), PeopleFormat.Date(to), cells, cells.Count(c => c.Status == "gap"));
    }

    /// <summary>Pure coverage assembly (unit-tested).</summary>
    internal static List<CoverageCell> BuildCells(
        DateTime from, DateTime to, IReadOnlyList<StaffingRuleRow> rules, IReadOnlyList<DemandRow> demand,
        IReadOnlyList<RosterCountRow> counts, IReadOnlyList<PoolRow> pool, IReadOnlyList<QualificationRow> qualifications,
        IReadOnlyList<LeaveRow> leave, IReadOnlyList<EmployeeSlotRow> rostered)
    {
        var demandBy = demand.GroupBy(d => (d.WorkDate.Date, d.LocationID)).ToDictionary(g => g.Key, g => g.Sum(d => d.DemandHours));
        var shiftsPerLocation = rules.Where(r => r.LocationID != null)
            .GroupBy(r => (r.DepartmentID, r.LocationID)).ToDictionary(g => g.Key, g => g.Count());
        var countBy = counts.GroupBy(c => (c.WorkDate.Date, c.DepartmentID, c.LocationID, c.ShiftID, c.Status))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Count));
        var qualified = qualifications.Select(q => (q.BusinessEntityID, q.LocationID)).ToHashSet();
        var leaveBy = leave.ToLookup(l => l.BusinessEntityID);
        var rosteredDays = rostered.Select(r => (r.BusinessEntityID, r.WorkDate.Date)).ToHashSet();

        var cells = new List<CoverageCell>();
        for (var date = from.Date; date <= to.Date; date = date.AddDays(1))
        {
            var workingDay = CoverageCalculator.IsWorkingDay(date);
            foreach (var rule in rules.OrderBy(r => r.DepartmentID).ThenBy(r => r.LocationID).ThenBy(r => r.ShiftID))
            {
                var published = countBy.GetValueOrDefault((date, rule.DepartmentID, rule.LocationID, rule.ShiftID, "Published"));
                var draft = countBy.GetValueOrDefault((date, rule.DepartmentID, rule.LocationID, rule.ShiftID, "Draft"));
                // The plant runs Mon–Fri: weekend cells appear only when someone is rostered, and need nobody.
                if (!workingDay && published == 0 && draft == 0)
                    continue;
                var required = !workingDay ? 0 : rule.LocationID is { } loc
                    ? CoverageCalculator.Required(demandBy.GetValueOrDefault((date, loc)),
                        shiftsPerLocation.GetValueOrDefault((rule.DepartmentID, rule.LocationID), 1), rule.HoursPerOperator, rule.MinHeadcount)
                    : Math.Max(rule.MinHeadcount, 0);

                var members = pool.Where(p => p.DepartmentID == rule.DepartmentID && p.ShiftID == rule.ShiftID
                    && (rule.LocationID is null || qualified.Contains((p.BusinessEntityID, rule.LocationID.Value)))).ToList();
                var onLeave = members.Count(m => leaveBy[m.BusinessEntityID].Any(l => date >= l.StartDate.Date && date <= l.EndDate.Date));
                var available = members.Count(m => !rosteredDays.Contains((m.BusinessEntityID, date))
                    && !leaveBy[m.BusinessEntityID].Any(l => date >= l.StartDate.Date && date <= l.EndDate.Date));

                cells.Add(new CoverageCell(PeopleFormat.Date(date), rule.DepartmentID, rule.Department, rule.LocationID,
                    rule.LocationName, rule.ShiftID, rule.Shift, required, published, draft, available, onLeave,
                    CoverageCalculator.Status(required, published)));
            }
        }
        return cells;
    }

    /// <summary>
    /// Gap cells in the next 7 days not seen by this process since they last closed. Cross-instance
    /// duplicates are absorbed by the enqueuer's per-location daily cool-down.
    /// </summary>
    public virtual async Task<IReadOnlyList<CoverageCell>> DetectNewGapsAsync(int? locationId = null, CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        var coverage = await GetCoverageAsync(today, today.AddDays(6), ct);
        var scoped = coverage.Cells.Where(c => locationId is null || c.LocationId == locationId).ToList();
        var gaps = scoped.Where(c => c.Status == "gap").ToList();
        var fresh = new List<CoverageCell>();
        foreach (var cell in scoped)
        {
            var key = $"{cell.WorkDate}|{cell.DepartmentId}|{cell.LocationId}|{cell.ShiftId}";
            if (cell.Status == "gap")
            {
                if (KnownGaps.TryAdd(key, DateTime.UtcNow)) fresh.Add(cell);
            }
            else
            {
                KnownGaps.TryRemove(key, out _);
            }
        }
        foreach (var stale in KnownGaps.Where(k => string.CompareOrdinal(k.Key, PeopleFormat.Date(today)) < 0).ToList())
            KnownGaps.TryRemove(stale.Key, out _);
        Logger.LogInformation("[People] Coverage check: {Gaps} gap(s), {New} new.", gaps.Count, fresh.Count);
        return fresh;
    }

    /// <summary>Detects new gaps and enqueues one <c>coverage-gap</c> AI HR Assistant run per affected location.</summary>
    public virtual async Task<int> DetectAndEnqueueAsync(IPeopleAgentEnqueuer enqueuer, int? locationId = null, CancellationToken ct = default)
    {
        var fresh = await DetectNewGapsAsync(locationId, ct);
        foreach (var group in fresh.GroupBy(c => c.LocationId))
        {
            var first = group.OrderBy(c => c.WorkDate).First();
            await enqueuer.EnqueueAsync("coverage-gap",
                $"{group.Count()} uncovered shift(s) at {first.LocationName ?? first.Department} from {first.WorkDate}", group.Key, ct);
        }
        return fresh.Count;
    }

    public async Task<IReadOnlyList<StaffingCandidate>> GetCandidatesAsync(
        DateTime workDate, int shiftId, int? departmentId, int? locationId, CancellationToken ct = default)
    {
        workDate = workDate.Date;
        var weekStart = workDate.AddDays(-(((int)workDate.DayOfWeek + 6) % 7));
        await using var conn = await OpenAsync(ct);
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT a.BusinessEntityID, d.FullName, CAST(a.DepartmentID AS int) AS DepartmentID, CAST(a.ShiftID AS int) AS ShiftID
            FROM People.vCurrentAssignment a
            JOIN HumanResources.Employee e ON e.BusinessEntityID = a.BusinessEntityID
            JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = a.BusinessEntityID
            WHERE e.CurrentFlag = 1 AND e.SalariedFlag = 0 AND (@departmentId IS NULL OR a.DepartmentID = @departmentId);

            SELECT BusinessEntityID, CAST(LocationID AS int) AS LocationID, CAST(Level AS int) AS Level
            FROM People.EmployeeQualification WHERE @locationId IS NOT NULL AND LocationID = @locationId;

            SELECT BusinessEntityID, StartDate, EndDate FROM People.TimeOffRequest
            WHERE Status = 'Approved' AND StartDate <= @workDate AND EndDate >= @workDate;

            SELECT BusinessEntityID, WorkDate, CAST(ShiftID AS int) AS ShiftID, RosterID FROM People.RosterAssignment
            WHERE Status IN ('Draft', 'Published') AND WorkDate BETWEEN DATEADD(day, -7, @workDate) AND DATEADD(day, 7, @workDate);

            """ + PeopleSql.ShiftSelect + ";",
            new { workDate, departmentId, locationId, weekStart }, cancellationToken: ct));

        var pool = (await grid.ReadAsync<PoolRow>()).ToList();
        var levels = (await grid.ReadAsync<QualificationRow>()).ToDictionary(q => q.BusinessEntityID, q => q.Level);
        var leave = (await grid.ReadAsync<LeaveRow>()).ToLookup(l => l.BusinessEntityID);
        var slots = (await grid.ReadAsync<EmployeeSlotRow>()).ToLookup(s => s.BusinessEntityID);
        var shifts = (await grid.ReadAsync<ShiftRow>()).ToDictionary(s => s.ShiftID, s => s.Window);

        var candidates = pool.Select(p =>
        {
            var existing = slots[p.BusinessEntityID].Select(s => new RosterSlot(s.WorkDate, s.ShiftID)).ToList();
            var onLeave = leave[p.BusinessEntityID].Any();
            var reasons = RosterRules.Validate(new RosterCheck(workDate, shiftId, locationId, locationId != null, existing,
                leave[p.BusinessEntityID].Select(l => new LeaveRange(l.StartDate, l.EndDate)).ToList(),
                levels.ContainsKey(p.BusinessEntityID) ? [locationId!.Value] : []), shifts);
            var weekHours = existing.Where(s => s.WorkDate >= weekStart && s.WorkDate < weekStart.AddDays(7))
                .Sum(s => shifts.TryGetValue(s.ShiftId, out var w) ? w.Hours : 8m);
            return new StaffingCandidate(p.BusinessEntityID, p.FullName ?? $"Employee {p.BusinessEntityID}",
                levels.TryGetValue(p.BusinessEntityID, out var level) ? level : null, p.ShiftID, weekHours,
                RosterRules.ConsecutiveDays(workDate, existing.Where(s => s.WorkDate.Date != workDate)),
                RosterRules.RestOk(workDate, shiftId, existing, shifts), onLeave,
                existing.Any(s => s.WorkDate.Date == workDate), reasons.Count == 0, reasons);
        });

        return candidates
            .OrderByDescending(c => c.Eligible)
            .ThenByDescending(c => c.QualificationLevel ?? 0)
            .ThenBy(c => c.CurrentShiftId == shiftId ? 0 : 1)
            .ThenBy(c => c.WeekHours)
            .ThenBy(c => c.FullName)
            .Take(100)
            .ToList();
    }
}
