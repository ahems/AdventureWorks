namespace api_functions.Services;

/// <summary>A shift's scheduled window; a shift whose end is not after its start (Night) spans midnight.</summary>
public readonly record struct ShiftWindow(int ShiftId, TimeSpan Start, TimeSpan End)
{
    public DateTime StartOn(DateTime workDate) => workDate.Date + Start;

    public DateTime EndOn(DateTime workDate) => End > Start ? workDate.Date + End : workDate.Date.AddDays(1) + End;

    public decimal Hours => (decimal)(End > Start ? End - Start : TimeSpan.FromDays(1) - Start + End).TotalHours;

    /// <summary>AdventureWorks shifts: Day 07–15, Evening 15–23, Night 23–07.</summary>
    public static readonly IReadOnlyDictionary<int, ShiftWindow> Defaults = new Dictionary<int, ShiftWindow>
    {
        [1] = new(1, TimeSpan.FromHours(7), TimeSpan.FromHours(15)),
        [2] = new(2, TimeSpan.FromHours(15), TimeSpan.FromHours(23)),
        [3] = new(3, TimeSpan.FromHours(23), TimeSpan.FromHours(7)),
    };
}

public static class TimecardExceptionCodes
{
    public const string MissedPunch = "MissedPunch";
    public const string LateArrival = "LateArrival";
    public const string EarlyLeave = "EarlyLeave";
    public const string NoShow = "NoShow";
    public const string UnapprovedOvertime = "UnapprovedOvertime";
    public const string OperationMismatch = "OperationMismatch";
    public const string RestBreach = "RestBreach";

    public static readonly IReadOnlyList<string> All =
        [MissedPunch, LateArrival, EarlyLeave, NoShow, UnapprovedOvertime, OperationMismatch, RestBreach];

    public static string[] Parse(string? codes) =>
        string.IsNullOrWhiteSpace(codes)
            ? []
            : codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string? Join(IEnumerable<string> codes)
    {
        var joined = string.Join(',', codes.Distinct());
        return joined.Length == 0 ? null : joined;
    }
}

public sealed record TimecardInput(
    DateTime WorkDate,
    ShiftWindow Shift,
    DateTime? ClockIn,
    DateTime? ClockOut,
    int BreakMinutes,
    decimal OperationHours,
    DateTime? PreviousClockOut = null,
    bool Salaried = false);

public sealed record TimecardResult(decimal RegularHours, decimal OvertimeHours, IReadOnlyList<string> Exceptions);

/// <summary>Pure timecard hours and exception computation.</summary>
public static class TimecardCalculator
{
    public const decimal RegularDayHours = 8m;
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);
    public const decimal OvertimeTolerance = 0.25m;
    public const decimal OperationTolerance = 0.25m;
    public static readonly TimeSpan MinimumRest = TimeSpan.FromHours(10);

    public static TimecardResult Compute(TimecardInput input)
    {
        var exceptions = new List<string>();
        if (input.ClockIn is null && input.ClockOut is null)
            return new TimecardResult(0m, 0m, [TimecardExceptionCodes.NoShow]);
        if (input.ClockIn is null || input.ClockOut is null || input.ClockOut <= input.ClockIn)
            return new TimecardResult(0m, 0m, [TimecardExceptionCodes.MissedPunch]);

        var clockIn = input.ClockIn.Value;
        var clockOut = input.ClockOut.Value;
        var worked = Math.Max(0m, (decimal)(clockOut - clockIn).TotalHours - Math.Max(0, input.BreakMinutes) / 60m);
        worked = Math.Round(worked, 2, MidpointRounding.AwayFromZero);
        var regular = Math.Min(worked, RegularDayHours);
        var overtime = Math.Max(0m, worked - RegularDayHours);

        if (!input.Salaried)
        {
            if (clockIn > input.Shift.StartOn(input.WorkDate) + Grace)
                exceptions.Add(TimecardExceptionCodes.LateArrival);
            if (clockOut < input.Shift.EndOn(input.WorkDate) - Grace)
                exceptions.Add(TimecardExceptionCodes.EarlyLeave);
        }
        if (overtime > OvertimeTolerance)
            exceptions.Add(TimecardExceptionCodes.UnapprovedOvertime);
        if (input.OperationHours > worked + OperationTolerance)
            exceptions.Add(TimecardExceptionCodes.OperationMismatch);
        if (input.PreviousClockOut is { } previous && clockIn - previous < MinimumRest)
            exceptions.Add(TimecardExceptionCodes.RestBreach);

        return new TimecardResult(regular, overtime, exceptions);
    }
}

public static class RosterReasons
{
    public const string DoubleBooking = "double-booking";
    public const string OnLeave = "on-approved-leave";
    public const string NotQualified = "not-qualified";
    public const string RestUnder10h = "rest-under-10h";
    public const string OverSixConsecutiveDays = "over-6-consecutive-days";
}

public sealed record RosterSlot(DateTime WorkDate, int ShiftId);

public sealed record LeaveRange(DateTime StartDate, DateTime EndDate)
{
    public bool Covers(DateTime date) => date.Date >= StartDate.Date && date.Date <= EndDate.Date;
}

public sealed record RosterCheck(
    DateTime WorkDate,
    int ShiftId,
    int? LocationId,
    bool QualificationRequired,
    IReadOnlyCollection<RosterSlot> ExistingAssignments,
    IReadOnlyCollection<LeaveRange> ApprovedLeave,
    IReadOnlyCollection<int> QualifiedLocations);

/// <summary>Pure roster validation: double booking, approved leave, qualification, rest and consecutive days.</summary>
public static class RosterRules
{
    public const int MaxConsecutiveDays = 6;

    public static IReadOnlyList<string> Validate(RosterCheck check, IReadOnlyDictionary<int, ShiftWindow>? shifts = null)
    {
        shifts ??= ShiftWindow.Defaults;
        var reasons = new List<string>();
        var date = check.WorkDate.Date;
        var existing = check.ExistingAssignments;

        if (existing.Any(a => a.WorkDate.Date == date))
            reasons.Add(RosterReasons.DoubleBooking);
        if (check.ApprovedLeave.Any(l => l.Covers(date)))
            reasons.Add(RosterReasons.OnLeave);
        if (check.QualificationRequired && check.LocationId is { } location && !check.QualifiedLocations.Contains(location))
            reasons.Add(RosterReasons.NotQualified);
        if (!RestOk(date, check.ShiftId, existing, shifts))
            reasons.Add(RosterReasons.RestUnder10h);
        if (ConsecutiveDays(date, existing) > MaxConsecutiveDays)
            reasons.Add(RosterReasons.OverSixConsecutiveDays);
        return reasons;
    }

    /// <summary>True when at least 10 hours separate the proposed shift from the neighbouring assignments.</summary>
    public static bool RestOk(DateTime workDate, int shiftId, IEnumerable<RosterSlot> existing,
        IReadOnlyDictionary<int, ShiftWindow>? shifts = null)
    {
        shifts ??= ShiftWindow.Defaults;
        if (!shifts.TryGetValue(shiftId, out var shift))
            return true;
        var start = shift.StartOn(workDate);
        var end = shift.EndOn(workDate);
        foreach (var other in existing)
        {
            if (other.WorkDate.Date == workDate.Date || !shifts.TryGetValue(other.ShiftId, out var otherShift))
                continue;
            if (Math.Abs((other.WorkDate.Date - workDate.Date).TotalDays) > 2)
                continue;
            var otherStart = otherShift.StartOn(other.WorkDate);
            var otherEnd = otherShift.EndOn(other.WorkDate);
            var gap = otherStart >= end ? otherStart - end : start - otherEnd;
            if (gap < TimecardCalculator.MinimumRest)
                return false;
        }
        return true;
    }

    /// <summary>Length of the consecutive-day run containing <paramref name="workDate"/> once it is added.</summary>
    public static int ConsecutiveDays(DateTime workDate, IEnumerable<RosterSlot> existing)
    {
        var days = existing.Select(a => a.WorkDate.Date).ToHashSet();
        days.Add(workDate.Date);
        var run = 1;
        for (var d = workDate.Date.AddDays(-1); days.Contains(d); d = d.AddDays(-1)) run++;
        for (var d = workDate.Date.AddDays(1); days.Contains(d); d = d.AddDays(1)) run++;
        return run;
    }
}

/// <summary>Pure staffing-coverage maths.</summary>
public static class CoverageCalculator
{
    /// <summary>Required headcount: demand spread evenly over the location's shifts, never below the rule minimum.</summary>
    public static int Required(decimal demandHours, int shiftsAtLocation, decimal hoursPerOperator, int minHeadcount)
    {
        var perShift = shiftsAtLocation > 0 ? demandHours / shiftsAtLocation : demandHours;
        var fromDemand = hoursPerOperator > 0 ? (int)Math.Ceiling(perShift / hoursPerOperator) : 0;
        return Math.Max(Math.Max(minHeadcount, 0), fromDemand);
    }

    public static string Status(int required, int rostered) =>
        rostered < required ? "gap" : rostered > required ? "over" : "ok";

    /// <summary>The plant works Monday to Friday, matching the seeded rosters and timecards.</summary>
    public static bool IsWorkingDay(DateTime date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
}

public sealed record PayrollInput(
    int BusinessEntityId,
    bool Salaried,
    decimal Rate,
    int PayFrequency,
    decimal StandardHours,
    decimal RegularHours,
    decimal OvertimeHours,
    decimal PaidLeaveHours,
    decimal OperationPostedAmount);

public sealed record PayrollLineResult(
    int BusinessEntityId,
    decimal SalariedAmount,
    decimal TimecardHours,
    decimal OperationPostedAmount,
    decimal IndirectAmount,
    decimal OvertimePremium,
    decimal PaidLeaveAmount,
    decimal AmountToPost);

/// <summary>
/// Pure payroll-run computation. Operation-posted labour is already in the ledger, so only the
/// remainder is posted: salaried pay (less operation-posted), indirect hourly time, the overtime
/// premium (the overtime base is already in the timecard hours) and paid leave.
/// </summary>
public static class PayrollCalculator
{
    public const decimal OvertimePremiumFactor = 0.5m;

    /// <summary>Standard salaried hours in a period: 8 hours per weekday.</summary>
    public static decimal StandardHours(DateTime start, DateTime end)
    {
        var hours = 0m;
        for (var d = start.Date; d <= end.Date; d = d.AddDays(1))
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                hours += 8m;
        return hours;
    }

    public static PayrollLineResult Compute(PayrollInput input)
    {
        var rate = Math.Max(0m, input.Rate);
        var posted = Math.Max(0m, input.OperationPostedAmount);
        var leaveHours = Math.Max(0m, input.PaidLeaveHours);
        var paidLeave = Round(leaveHours * rate);
        decimal salaried = 0m, indirect = 0m, premium = 0m, hours;

        if (input.Salaried)
        {
            hours = Math.Max(0m, input.StandardHours - leaveHours);
            salaried = Round(hours * rate);
            var toPost = Math.Max(0m, salaried - posted) + paidLeave;
            return new PayrollLineResult(input.BusinessEntityId, salaried, hours, posted, 0m, 0m, paidLeave, Round(toPost));
        }

        hours = Math.Max(0m, input.RegularHours) + Math.Max(0m, input.OvertimeHours);
        indirect = Round(Math.Max(0m, hours * rate - posted));
        premium = Round(Math.Max(0m, input.OvertimeHours) * rate * OvertimePremiumFactor);
        return new PayrollLineResult(input.BusinessEntityId, salaried, hours, posted, indirect, premium, paidLeave,
            Round(indirect + premium + paidLeave));
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

/// <summary>PII helpers for People responses.</summary>
public static class PeoplePrivacy
{
    public const int MinimumGroupSize = 5;
    public const string MaskPrefix = "•••••";

    public static string MaskNationalId(string? nationalId)
    {
        var digits = nationalId?.Trim() ?? string.Empty;
        return digits.Length <= 4 ? MaskPrefix : MaskPrefix + digits[^4..];
    }

    public static bool Suppressed(int count) => count < MinimumGroupSize;

    public static decimal? Median(IReadOnlyCollection<decimal> values)
    {
        if (values.Count == 0) return null;
        var sorted = values.Order().ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : Math.Round((sorted[mid - 1] + sorted[mid]) / 2m, 4);
    }

    /// <summary>Annualised pay from an hourly AdventureWorks rate (2080 hours per year).</summary>
    public static decimal Annualise(decimal hourlyRate) => Math.Round(hourlyRate * 2080m, 2);
}
