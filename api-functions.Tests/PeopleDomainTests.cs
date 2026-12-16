using System.Text.Json;
using api_functions.Functions;
using api_functions.Services;
using Xunit;

namespace api_functions.Tests;

public class PeopleDomainTests
{
    private static readonly DateTime D = new(2024, 3, 4); // Monday
    private static readonly ShiftWindow Day = ShiftWindow.Defaults[1];
    private static readonly ShiftWindow Night = ShiftWindow.Defaults[3];

    // ---- Composed list SQL ----

    [Fact]
    public void ListSql_KeepsFiltersSeparateFromTheSharedSelect()
    {
        foreach (var sql in new[] { TimekeepingService.ListSql, TimeOffService.ListSql })
        {
            Assert.DoesNotMatch(@"\wWHERE\b", sql);
            Assert.Matches(@"\sWHERE \(@\w+ IS NULL", sql);
        }
    }

    [Theory]
    [InlineData("2026-12-15", false)] // second day of the new period: still under review
    [InlineData("2026-12-16", false)]
    [InlineData("2026-12-17", true)]  // third day: locked
    public void PayPeriod_StaysOpenForReviewIntoTheNextPeriod(string today, bool locked)
    {
        var previousPeriodEnd = new DateTime(2026, 12, 13);
        Assert.Equal(locked, previousPeriodEnd < TimekeepingService.LockEndedBefore(DateTime.Parse(today)));
    }

    // ---- TimecardCalculator ----

    [Fact]
    public void Timecard_OnTimeShiftIsCleanEightHours()
    {
        var r = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), D.AddHours(15.5), 30, 8m));
        Assert.Equal(8m, r.RegularHours);
        Assert.Equal(0m, r.OvertimeHours);
        Assert.Empty(r.Exceptions);
    }

    [Fact]
    public void Timecard_MissingPunchesAreNoShowOrMissedPunch()
    {
        Assert.Equal([TimecardExceptionCodes.NoShow], TimecardCalculator.Compute(new TimecardInput(D, Day, null, null, 0, 0m)).Exceptions);
        Assert.Equal([TimecardExceptionCodes.MissedPunch], TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), null, 30, 0m)).Exceptions);
    }

    [Fact]
    public void Timecard_FlagsLateEarlyOvertimeMismatchAndRest()
    {
        var late = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7).AddMinutes(20), D.AddHours(15.5), 30, 0m));
        Assert.Contains(TimecardExceptionCodes.LateArrival, late.Exceptions);

        var early = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), D.AddHours(14), 30, 0m));
        Assert.Contains(TimecardExceptionCodes.EarlyLeave, early.Exceptions);

        var overtime = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), D.AddHours(17.5), 30, 9m));
        Assert.Equal(8m, overtime.RegularHours);
        Assert.Equal(2m, overtime.OvertimeHours);
        Assert.Contains(TimecardExceptionCodes.UnapprovedOvertime, overtime.Exceptions);
        Assert.DoesNotContain(TimecardExceptionCodes.OperationMismatch, overtime.Exceptions);

        var mismatch = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), D.AddHours(15.5), 30, 9m));
        Assert.Contains(TimecardExceptionCodes.OperationMismatch, mismatch.Exceptions);

        var rest = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(7), D.AddHours(15.5), 30, 0m, D.AddHours(-1)));
        Assert.Contains(TimecardExceptionCodes.RestBreach, rest.Exceptions);
    }

    [Fact]
    public void Timecard_NightShiftSpansMidnightAndSalariedIgnoresShiftTimes()
    {
        var night = TimecardCalculator.Compute(new TimecardInput(D, Night, D.AddHours(23), D.AddDays(1).AddHours(7.5), 30, 0m));
        Assert.Equal(8m, night.RegularHours);
        Assert.Empty(night.Exceptions);

        var salaried = TimecardCalculator.Compute(new TimecardInput(D, Day, D.AddHours(9), D.AddHours(17.5), 30, 0m, Salaried: true));
        Assert.Empty(salaried.Exceptions);
    }

    // ---- RosterRules ----

    private static RosterCheck Check(int shiftId = 1, RosterSlot[]? existing = null, LeaveRange[]? leave = null,
        bool qualificationRequired = false, int[]? qualified = null) =>
        new(D, shiftId, 10, qualificationRequired, existing ?? [], leave ?? [], qualified ?? []);

    [Fact]
    public void Roster_ValidAssignmentHasNoReasons() =>
        Assert.Empty(RosterRules.Validate(Check(existing: [new(D.AddDays(-1), 1)], qualificationRequired: true, qualified: [10])));

    [Fact]
    public void Roster_DoubleBooking() =>
        Assert.Contains(RosterReasons.DoubleBooking, RosterRules.Validate(Check(existing: [new(D, 2)])));

    [Fact]
    public void Roster_ApprovedLeave() =>
        Assert.Equal([RosterReasons.OnLeave], RosterRules.Validate(Check(leave: [new(D.AddDays(-1), D.AddDays(1))])));

    [Fact]
    public void Roster_QualificationRequired()
    {
        Assert.Equal([RosterReasons.NotQualified], RosterRules.Validate(Check(qualificationRequired: true, qualified: [11])));
        Assert.Empty(RosterRules.Validate(Check(qualificationRequired: false, qualified: [11])));
    }

    [Fact]
    public void Roster_RestUnderTenHoursIncludingNightAcrossMidnight()
    {
        // Night D-1 ends at 07:00 on D; a Day shift on D starts at 07:00.
        Assert.Equal([RosterReasons.RestUnder10h], RosterRules.Validate(Check(1, [new(D.AddDays(-1), 3)])));
        // Evening D-1 ends 23:00; Day D starts 07:00 (8h).
        Assert.Contains(RosterReasons.RestUnder10h, RosterRules.Validate(Check(1, [new(D.AddDays(-1), 2)])));
        // Night on D ends 07:00 D+1; Day D+1 is checked from the other side.
        Assert.False(RosterRules.RestOk(D.AddDays(1), 1, [new(D, 3)]));
        Assert.True(RosterRules.RestOk(D, 1, [new(D.AddDays(-1), 1)]));
    }

    [Fact]
    public void Roster_MoreThanSixConsecutiveDays()
    {
        RosterSlot[] six = Enumerable.Range(1, 6).Select(i => new RosterSlot(D.AddDays(-i), 1)).ToArray();
        Assert.Equal([RosterReasons.OverSixConsecutiveDays], RosterRules.Validate(Check(existing: six)));
        Assert.Empty(RosterRules.Validate(Check(existing: six[..5])));
        Assert.Equal(7, RosterRules.ConsecutiveDays(D, [.. six[..3], new(D.AddDays(1), 1), new(D.AddDays(2), 1), new(D.AddDays(3), 1)]));
    }

    // ---- Coverage ----

    [Theory]
    [InlineData(48, 3, 8, 1, 2)]
    [InlineData(0, 3, 8, 2, 2)]
    [InlineData(17, 1, 8, 0, 3)]
    [InlineData(10, 0, 0, 1, 1)]
    public void Coverage_RequiredHeadcount(decimal demand, int shifts, decimal perOperator, int min, int expected) =>
        Assert.Equal(expected, CoverageCalculator.Required(demand, shifts, perOperator, min));

    [Fact]
    public void Coverage_StatusAndCells()
    {
        Assert.Equal("gap", CoverageCalculator.Status(2, 1));
        Assert.Equal("ok", CoverageCalculator.Status(2, 2));
        Assert.Equal("over", CoverageCalculator.Status(2, 3));

        var cells = StaffingCoverageService.BuildCells(D, D,
            [new StaffingRuleRow { DepartmentID = 7, Department = "Production", LocationID = 10, LocationName = "Frame Forming", ShiftID = 1, Shift = "Day", MinHeadcount = 1, HoursPerOperator = 8m }],
            [new DemandRow { WorkDate = D, LocationID = 10, DemandHours = 24m }],
            [new RosterCountRow { WorkDate = D, DepartmentID = 7, LocationID = 10, ShiftID = 1, Status = "Published", Count = 1 },
             new RosterCountRow { WorkDate = D, DepartmentID = 7, LocationID = 10, ShiftID = 1, Status = "Draft", Count = 1 }],
            new[] { 1, 2, 3, 4 }.Select(id => new PoolRow { BusinessEntityID = id, DepartmentID = 7, ShiftID = 1 }).ToList(),
            new[] { 1, 2, 3 }.Select(id => new QualificationRow { BusinessEntityID = id, LocationID = 10, Level = 2 }).ToList(),
            [new LeaveRow { BusinessEntityID = 2, StartDate = D, EndDate = D }],
            [new EmployeeSlotRow { BusinessEntityID = 1, WorkDate = D, ShiftID = 1, RosterID = 1 }]);

        var cell = Assert.Single(cells);
        Assert.Equal(3, cell.Required);
        Assert.Equal(1, cell.Rostered);
        Assert.Equal(1, cell.Draft);
        Assert.Equal(1, cell.Available);
        Assert.Equal(1, cell.OnLeave);
        Assert.Equal("gap", cell.Status);

        var row = Assert.Single(RosterService.ToManufacturingCoverage(cells));
        Assert.Equal((10, "Frame Forming", 1, "Day", 7, "Production", 3, 1, "gap"),
            (row.LocationId, row.LocationName, row.ShiftId, row.Shift, row.DepartmentId, row.Department, row.Required, row.Rostered, row.Status));
    }

    // ---- Payroll ----

    [Fact]
    public void Coverage_WeekendsNeedNobodyAndAppearOnlyWhenRostered()
    {
        var saturday = D.AddDays(5);
        var sunday = D.AddDays(6);
        var cells = StaffingCoverageService.BuildCells(D.AddDays(4), sunday,
            [new StaffingRuleRow { DepartmentID = 7, Department = "Production", LocationID = 10, LocationName = "Frame Forming", ShiftID = 1, Shift = "Day", MinHeadcount = 2, HoursPerOperator = 8m }],
            [new DemandRow { WorkDate = saturday, LocationID = 10, DemandHours = 40m }],
            [new RosterCountRow { WorkDate = sunday, DepartmentID = 7, LocationID = 10, ShiftID = 1, Status = "Published", Count = 1 }],
            [], [], [], []);

        Assert.Equal(["2024-03-08", "2024-03-10"], cells.Select(c => c.WorkDate));
        Assert.Equal(("gap", 2), (cells[0].Status, cells[0].Required));
        Assert.Equal(("over", 0), (cells[1].Status, cells[1].Required));
    }

    [Fact]
    public void Payroll_HourlyPostsIndirectRemainderPremiumAndLeave()
    {
        var line = PayrollCalculator.Compute(new PayrollInput(1, false, 20m, 2, 80m, 8m, 2m, 4m, 100m));
        Assert.Equal(10m, line.TimecardHours);
        Assert.Equal(100m, line.IndirectAmount);
        Assert.Equal(20m, line.OvertimePremium);
        Assert.Equal(80m, line.PaidLeaveAmount);
        Assert.Equal(200m, line.AmountToPost);
    }

    [Fact]
    public void Payroll_OperationPostedBeyondTimecardsNeverGoesNegative()
    {
        var line = PayrollCalculator.Compute(new PayrollInput(1, false, 20m, 2, 80m, 8m, 0m, 0m, 500m));
        Assert.Equal(0m, line.IndirectAmount);
        Assert.Equal(0m, line.AmountToPost);
    }

    [Fact]
    public void Payroll_SalariedUsesStandardHoursLessLeaveAndPosted()
    {
        var standard = PayrollCalculator.StandardHours(D, D.AddDays(13));
        Assert.Equal(80m, standard);
        var line = PayrollCalculator.Compute(new PayrollInput(2, true, 30m, 2, standard, 0m, 0m, 8m, 160m));
        Assert.Equal(2160m, line.SalariedAmount);
        Assert.Equal(240m, line.PaidLeaveAmount);
        Assert.Equal(2240m, line.AmountToPost);
    }

    [Fact]
    public void Payroll_BuildLinesDropsEmptyLinesAndReferenceIdIsStable()
    {
        var lines = PayrollRunService.BuildLines(
        [
            new PayrollSourceRow { BusinessEntityID = 1, Rate = 20m, PayFrequency = 2, RegularHours = 8m },
            new PayrollSourceRow { BusinessEntityID = 2, Rate = 20m, PayFrequency = 2 },
        ], D, D.AddDays(13));
        Assert.Equal(1, Assert.Single(lines).BusinessEntityId);
        Assert.Equal("PAYRUN-12-34", PayrollRunService.ReferenceId(12, 34));
    }

    // ---- PII ----

    private static readonly EmployeeSummary Summary =
        new(5, "Ana Lee", "Technician", 7, "Production", 1, "Day", "2020-01-01", false, true, null, 3, "ana@adventure-works.com");

    private static readonly SensitiveRow Sensitive = new()
    {
        NationalIDNumber = "123456789", BirthDate = new DateTime(1990, 1, 1), MaritalStatus = "S", Gender = "F", VacationHours = 40,
    };

    [Fact]
    public void Privacy_NationalIdIsAlwaysMasked()
    {
        Assert.Equal("•••••6789", PeoplePrivacy.MaskNationalId("123456789"));
        Assert.Equal("•••••", PeoplePrivacy.MaskNationalId("123"));
        Assert.Equal("•••••", PeoplePrivacy.MaskNationalId(null));
    }

    [Fact]
    public void Profile_OmitsPayAndSensitiveWithoutTheirScopes()
    {
        var profile = PeopleDirectoryService.BuildProfile(Summary, null, 0, Sensitive, [], [], [], [], pay: null, includeSensitive: false);
        Assert.Null(profile.Pay);
        Assert.Null(profile.Sensitive);
        var json = JsonSerializer.Serialize(profile);
        Assert.DoesNotContain("123456789", json);
        Assert.DoesNotContain("6789", json);
        Assert.Equal(40, profile.VacationHours);
    }

    [Fact]
    public void Profile_SensitiveBlockMasksNationalId()
    {
        var profile = PeopleDirectoryService.BuildProfile(Summary, null, 0, Sensitive, [], [], [], [],
            new PayRow { Rate = 25m, PayFrequency = 2, RateChangeDate = D }, includeSensitive: true);
        Assert.Equal(25m, profile.Pay!.CurrentRate);
        Assert.Equal("•••••6789", profile.Sensitive!.NationalIdMasked);
        Assert.DoesNotContain("123456789", JsonSerializer.Serialize(profile));
    }

    private static List<CompensationRow> Rows(string title, int count, string shift = "Day") =>
        Enumerable.Range(0, count).Select(i => new CompensationRow
        {
            BusinessEntityID = i, JobTitle = title, Department = title, Shift = shift, HireDate = D.AddYears(-3), Rate = 20m + i, PayFrequency = 1,
        }).ToList();

    [Fact]
    public void Compensation_AggregatesBelowFiveAreSuppressed()
    {
        var rows = Rows("Technician", 5).Concat(Rows("Lead", 4, "Night")).ToList();

        var bands = CompensationService.BuildBands(rows);
        var tech = bands.Single(b => b.JobTitle == "Technician");
        Assert.False(tech.Suppressed);
        Assert.Equal(22m, tech.Median);
        var lead = bands.Single(b => b.JobTitle == "Lead");
        Assert.True(lead.Suppressed);
        Assert.Null(lead.Min);
        Assert.Null(lead.Median);
        Assert.Null(lead.Max);

        Assert.Null(CompensationService.BuildDepartments(rows).Single(d => d.Department == "Lead").AnnualisedPay);

        var equity = CompensationService.BuildEquity(rows, D);
        Assert.Equal(["department", "shift", "tenure"], equity.Select(e => e.Dimension).Distinct().Order().ToArray());
        Assert.All(equity.Where(e => e.Count < 5), e => Assert.True(e.Suppressed && e.MedianRate is null));
        Assert.Contains(equity, e => e is { Dimension: "tenure", Group: "2-5 years", Count: 9, Suppressed: false });
    }

    [Fact]
    public void Compensation_InputsCarryNoGenderAgeOrMaritalStatus()
    {
        var names = typeof(CompensationRow).GetProperties().Select(p => p.Name).ToArray();
        Assert.DoesNotContain(names, n => n.Contains("Gender") || n.Contains("Birth") || n.Contains("Marital") || n.Contains("Age"));
    }

    // ---- Recruiting ----

    private const string ResumeXml = """
        <ns:Resume xmlns:ns="http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/Resume">
          <ns:Name><ns:Name.Prefix>Mr.</ns:Name.Prefix><ns:Name.First>Shai</ns:Name.First><ns:Name.Last>Bassli</ns:Name.Last></ns:Name>
          <ns:Skills>  Machinist with   CNC experience.  </ns:Skills>
          <ns:Employment>
            <ns:Emp.StartDate>2000-06-01Z</ns:Emp.StartDate><ns:Emp.EndDate>2002-06-01Z</ns:Emp.EndDate>
            <ns:Emp.OrgName>Wingtip Toys</ns:Emp.OrgName><ns:Emp.JobTitle>Machinist</ns:Emp.JobTitle>
            <ns:Emp.Responsibility>Ran lathes.</ns:Emp.Responsibility>
            <ns:Emp.FunctionCategory>Production</ns:Emp.FunctionCategory><ns:Emp.IndustryCategory>Manufacturing</ns:Emp.IndustryCategory>
          </ns:Employment>
          <ns:Employment>
            <ns:Emp.StartDate>2002-07-01Z</ns:Emp.StartDate><ns:Emp.EndDate>2004-07-01Z</ns:Emp.EndDate>
            <ns:Emp.OrgName>Fabrikam</ns:Emp.OrgName><ns:Emp.JobTitle>Lead Machinist</ns:Emp.JobTitle>
          </ns:Employment>
          <ns:Education><ns:Edu.Degree>Bachelor</ns:Edu.Degree><ns:Edu.Major>Engineering</ns:Edu.Major></ns:Education>
          <ns:Address><ns:Addr.Street>567 Secret Lane</ns:Addr.Street><ns:Addr.PostalCode>98052</ns:Addr.PostalCode></ns:Address>
          <ns:EMail>shai@example.com</ns:EMail>
          <ns:Telephone><ns:Telephone.Number>555-0100</ns:Telephone.Number></ns:Telephone>
        </ns:Resume>
        """;

    [Fact]
    public void Resume_ParsesProfileWithoutContactData()
    {
        var resume = ResumeParser.Parse(ResumeXml, new DateTime(2005, 1, 1))!;
        Assert.Equal("Shai Bassli", resume.Name);
        Assert.Equal("Lead Machinist", resume.CurrentTitle);
        Assert.Equal(4.0m, resume.YearsExperience);
        Assert.Equal(["Production", "Manufacturing", "Engineering"], resume.Skills);
        Assert.Equal("Bachelor, Engineering", resume.Education);
        Assert.Equal("Machinist with CNC experience.", resume.Summary);
        Assert.Equal("2002-07-01", resume.Employment[0].StartDate);

        var json = JsonSerializer.Serialize(RecruitingService.ToDetail(new JobCandidateRow { JobCandidateID = 1, Resume = ResumeXml }));
        Assert.DoesNotContain("Secret Lane", json);
        Assert.DoesNotContain("98052", json);
        Assert.DoesNotContain("shai@example.com", json);
        Assert.DoesNotContain("555-0100", json);
    }

    [Fact]
    public void Resume_InvalidXmlReturnsNull()
    {
        Assert.Null(ResumeParser.Parse("<not-closed"));
        Assert.Null(ResumeParser.Parse(null));
    }

    // ---- Directory, timekeeping helpers ----

    [Fact]
    public void OrgChart_SubtreeFromRoot()
    {
        EmployeeSummary E(int id, int? manager, int level) => Summary with { BusinessEntityId = id, FullName = $"E{id}", ManagerId = manager, OrganizationLevel = level };
        var all = new[] { E(1, null, 0), E(2, 1, 1), E(3, 1, 1), E(4, 2, 2), E(5, null, 0) };

        var subtree = PeopleDirectoryService.BuildOrgChart(all, 2);
        Assert.Equal([2, 4], subtree.Select(n => n.BusinessEntityId).ToArray());
        Assert.Equal(2, PeopleDirectoryService.BuildOrgChart(all, null).Single(n => n.BusinessEntityId == 1).DirectReports);
    }

    [Fact]
    public void Timecards_SummaryCountsExceptionsByCode()
    {
        var s = TimekeepingService.Summarise([("LateArrival,NoShow", "Submitted"), (null, "Approved"), ("LateArrival", "Corrected")]);
        Assert.Equal((3, 1, 2, 1, 2), (s.Total, s.Clean, s.Exceptions, s.Approved, s.Pending));
        Assert.Equal(2, s.ByCode[TimecardExceptionCodes.LateArrival]);
        Assert.Equal(1, s.ByCode[TimecardExceptionCodes.NoShow]);
    }

    [Fact]
    public void SimulatedPunches_AreDeterministicAndProduceExceptions()
    {
        Assert.Equal(SimulatedPunches.Bucket(42, D), SimulatedPunches.Bucket(42, D));
        var buckets = Enumerable.Range(1, 2000).Select(id => SimulatedPunches.Bucket(id, D)).ToList();
        Assert.All(buckets, b => Assert.InRange(b, 0, 99));
        Assert.Contains(0, buckets);

        var noShowId = Enumerable.Range(1, 2000).First(id => SimulatedPunches.Bucket(id, D) == 0);
        var noShow = SimulatedPunches.For(noShowId, D, Day, salaried: false);
        Assert.Null(noShow.ClockIn);
        Assert.Equal(D.AddHours(8), SimulatedPunches.For(noShowId, D, Day, salaried: true).ClockIn);
    }

    // ---- Workforce overlay ----

    [Fact]
    public void Overlay_PublishedRosterPlacesWorkersAndLeaveBlocksThem()
    {
        var entries = new[]
        {
            new RosterOverlayEntry(1, D, 1, "Day", Day.Start, Day.End, 10, "Frame Forming"),
            new RosterOverlayEntry(4, D.AddDays(-1), 3, "Night", Night.Start, Night.End, 20, "Paint"),
        };
        var snapshot = new RosterOverlaySnapshot(D, entries, [2]);
        var at10 = D.AddHours(10);

        Assert.Equal((null, 10, "Frame Forming"), snapshot.Apply(1, at10));
        Assert.Equal(("on-leave", null, null), snapshot.Apply(2, at10));
        Assert.Equal(("off-shift", null, null), snapshot.Apply(3, at10));
        Assert.Equal((null, 20, "Paint"), snapshot.Apply(4, D.AddHours(3)));
        Assert.Equal("off-shift", snapshot.Apply(1, D.AddHours(18))!.Value.Status);
    }

    [Fact]
    public void Overlay_WithoutPublishedRosterKeepsDefaultsExceptLeave()
    {
        var snapshot = new RosterOverlaySnapshot(D, [], [2]);
        Assert.False(snapshot.HasPublishedRoster);
        Assert.Null(snapshot.Apply(1, D.AddHours(10)));
        Assert.Equal("on-leave", snapshot.Apply(2, D.AddHours(10))!.Value.Status);
    }

    [Fact]
    public void CoverageHookIsThrottled()
    {
        var t = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(DatabaseChangeNotifications.TryClaimCoverageCheck(t));
        Assert.False(DatabaseChangeNotifications.TryClaimCoverageCheck(t.AddMinutes(1)));
        Assert.True(DatabaseChangeNotifications.TryClaimCoverageCheck(t.Add(DatabaseChangeNotifications.CoverageCheckInterval)));
    }
}
