using System.ComponentModel;
using AdventureWorks.Services;
using ModelContextProtocol.Server;

namespace AdventureWorks.Tools;

/// <summary>
/// MCP tools over People (HR): the employee directory, time and attendance, rosters, staffing
/// coverage, recruiting and aggregate compensation. Reads require people.read (compensation
/// people.pay.read); the three roster/timecard actions require people.write. No tool returns
/// protected attributes (national ID, birth date, marital status, gender), and no tool changes pay.
/// </summary>
[McpServerToolType]
public class PeopleMcpTools
{
    private readonly PeopleService _people;

    public PeopleMcpTools(PeopleService people) => _people = people;

    [McpServerTool]
    [Description("Get the People (HR) overview: total headcount split into hourly and salaried staff, headcount per department (with department group), open timecard exceptions, pending time-off requests, uncovered roster shifts in the next 7 days and the current pay period (id, dates, status). Start here for any staffing, attendance or roster question, then drill in with get_staffing_coverage (where the gaps are), get_timecard_exceptions (attendance problems), get_time_off_calendar (who is away) and search_employees (who works where).")]
    public Task<string> get_people_overview() => _people.GetOverviewAsync();

    [McpServerTool]
    [Description("Search the employee directory. Returns a page of employees with businessEntityId, full name, job title, department, shift, hire date, salaried flag, current flag, manager id, organisation level and work email, plus nextCursor for the next page. No pay, national ID, birth date, marital status or gender is returned. Use to find staff in a department or shift, or to resolve a name to a businessEntityId before calling get_employee_profile.")]
    public Task<string> search_employees(
        [Description("Optional text matched against name, job title and email.")] string? search = null,
        [Description("Optional HumanResources DepartmentID filter (for example 7 Production, 9 Human Resources).")] int? departmentId = null,
        [Description("Optional ShiftID filter: 1 Day, 2 Evening, 3 Night.")] int? shiftId = null,
        [Description("Optional pay type filter: 'hourly' or 'salaried'.")] string? type = null,
        [Description("True (default) for current employees only; false to include former employees.")] bool current = true,
        [Description("Page size (1-100). Default 50.")] int first = 50,
        [Description("Optional nextCursor value from a previous page.")] string? after = null)
        => _people.SearchEmployeesAsync(search, departmentId, shiftId, type, current, first, after);

    [McpServerTool]
    [Description("Get one employee's work profile: job title, department, shift, manager and direct-report count, vacation and sick-leave balances (hours), department/shift history, work-centre qualifications (location and level), the last 5 timecards (date, shift, hours, exceptions, status) and roster assignments for the next 14 days. The current pay rate is included only when the caller holds people.pay.read. Protected attributes (national ID, birth date, marital status, gender) are always removed and must never be inferred. Use before rostering, transferring or proposing anything for a named person.")]
    public Task<string> get_employee_profile(
        [Description("Employee BusinessEntityID (from search_employees).")] int businessEntityId)
        => _people.GetEmployeeProfileAsync(businessEntityId);

    [McpServerTool]
    [Description("Get the organisation chart of current employees (up to 300 nodes): businessEntityId, full name, job title, department, managerId, organisation level and direct-report count. Use to find a manager chain, span of control or who approves for a team.")]
    public Task<string> get_org_chart(
        [Description("Optional BusinessEntityID of the manager to root the chart at. Omit for the whole company.")] int? rootId = null)
        => _people.GetOrgChartAsync(rootId);

    [McpServerTool]
    [Description("List timecards that have exceptions (for example missed punch, overtime, short rest, late or unrostered) with timecardId, businessEntityId, work date, shift, department, work centre, regular, overtime and operation hours, exception codes and decision status, plus a summary (total, clean, exceptions, counts by exception code, approved, pending). Use to explain attendance problems or overtime. Exception cards always need a person; only approve_clean_timecards may approve, and only exception-free cards.")]
    public Task<string> get_timecard_exceptions(
        [Description("Optional pay period id. Defaults to the current pay period.")] int? payPeriodId = null,
        [Description("Optional exception code filter. Omit for any exception.")] string? exceptionCode = null,
        [Description("Optional status filter, e.g. 'Open', 'Submitted', 'Approved' or 'Rejected'.")] string? status = null,
        [Description("Optional DepartmentID filter.")] int? departmentId = null,
        [Description("Page size (1-200). Default 25.")] int first = 25,
        [Description("Optional nextCursor value from a previous page.")] string? after = null)
        => _people.GetTimecardExceptionsAsync(payPeriodId, exceptionCode, status, departmentId, first, after);

    [McpServerTool]
    [Description("List time-off requests (approved, pending and rejected) in a date range: employee, department, leave type, start and end dates, hours, status, decision, remaining balance after the request and the number of roster assignments it conflicts with. Use to know who is unavailable before rostering. Never roster someone on approved leave. Time-off decisions are always made by a person.")]
    public Task<string> get_time_off_calendar(
        [Description("Optional status filter: 'Pending', 'Approved' or 'Rejected'.")] string? status = null,
        [Description("Optional start date (yyyy-MM-dd).")] string? from = null,
        [Description("Optional end date (yyyy-MM-dd).")] string? to = null)
        => _people.GetTimeOffCalendarAsync(status, from, to);

    [McpServerTool]
    [Description("Compare staffing demand with the roster for work date × department × work centre × shift cells: required heads, published rostered heads, draft heads, available qualified staff, staff on leave and status 'gap', 'ok' or 'over', plus the total gap count. Returns only gap cells unless status says otherwise, largest shortfall first and at most 15 cells (matchingCells and omittedCells give the full count). Weekends appear only when someone is rostered. Defaults to today through today+13. Use to find where cover is short; pass candidates=true to get who can fill the largest gaps in the same call.")]
    public Task<string> get_staffing_coverage(
        [Description("Optional start date (yyyy-MM-dd). Defaults to today.")] string? from = null,
        [Description("Optional end date (yyyy-MM-dd). Defaults to today + 13 days.")] string? to = null,
        [Description("Cells to return: 'gap' (default), 'ok', 'over' or 'all'.")] string? status = null,
        [Description("True to embed, in each of the 4 largest gap cells, the best 4 eligible candidates with eligibleCount and ineligibleReasons (saves calling get_qualified_available_staff per gap). Default false.")] bool candidates = false)
        => _people.GetStaffingCoverageAsync(from, to, status, candidates);

    [McpServerTool]
    [Description("List candidate employees for one roster cell with eligibility: qualification level, current shift, hours already worked this week, consecutive days worked, whether the 10-hour rest rule is met, whether they are on leave or already rostered, for the best 10 eligible candidates (already ranked), plus eligibleCount, candidatesChecked and ineligibleReasons (count per reason). Only eligible candidates may be drafted. Prefer same-shift staff, then cross-shift moves, then overtime.")]
    public Task<string> get_qualified_available_staff(
        [Description("Work date (yyyy-MM-dd).")] string workDate,
        [Description("ShiftID: 1 Day, 2 Evening, 3 Night.")] int shiftId,
        [Description("DepartmentID of the cell.")] int departmentId,
        [Description("Optional Production.Location LocationID (work centre) of the cell.")] int? locationId = null)
        => _people.GetQualifiedAvailableStaffAsync(workDate, shiftId, departmentId, locationId);

    [McpServerTool]
    [Description("List recruiting candidates parsed from their résumés: name, current title, years of experience, skills, education and a short summary (no address, phone or email). Pass jobCandidateId to get one candidate with their employment history. Use only to support advisory hiring recommendations; never contact or hire anyone.")]
    public Task<string> get_recruiting_pipeline(
        [Description("Optional JobCandidateID for one candidate's detail and employment history.")] int? jobCandidateId = null)
        => _people.GetRecruitingPipelineAsync(jobCandidateId);

    [McpServerTool]
    [Description("Get aggregate compensation (people.pay.read): pay bands per job title (count, min, median, max, pay frequency; suppressed when fewer than 5 people), annualised pay per department, recent rate changes, pay-equity aggregates by department, shift and tenure only (groups under 5 suppressed), and payroll reconciliation per pay period (timecard pay, salaried pay, operation-posted and payroll-run-posted amounts, gap). Use to cost staffing options and to cite band position for advisory pay recommendations. This tool never changes pay.")]
    public Task<string> get_compensation_summary() => _people.GetCompensationSummaryAsync();

    [McpServerTool]
    [Description("Create Draft roster assignments (people.write) for one AI HR Assistant run: each item rosters one employee on one work date, shift and department (optionally a work centre). Drafts are not visible to operations until published. Each item is validated independently by the server (double-booking, approved leave, qualification, at least 10 h rest between shifts, at most 6 consecutive days); the result lists created rows (with rosterId) and rejected items with the reasons. Do not retry a rejected item unchanged. At most 50 items per call. Use the rosterIds of created rows in a roster_assignment proposal.")]
    public Task<string> draft_roster_assignments(
        [Description("Roster drafts to create (1-50 items).")] RosterDraftRequest[] assignments,
        [Description("RunID of the current AI HR Assistant run; drafts are linked to it.")] string agentRunId,
        [Description("Optional proposal id to link the drafts to.")] string? proposalId = null)
        => _people.DraftRosterAssignmentsAsync(assignments, agentRunId, proposalId);

    [McpServerTool]
    [Description("Publish the Draft roster assignments that this AI HR Assistant run created (people.write) for a date range, making them the operational roster (manufacturing is notified). Only drafts with Source AI and the given agentRunId are published; human drafts and other runs' drafts are never touched. Returns {published}. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> publish_roster_drafts(
        [Description("RunID of the current AI HR Assistant run that created the drafts.")] string agentRunId,
        [Description("First work date to publish (yyyy-MM-dd).")] string from,
        [Description("Last work date to publish (yyyy-MM-dd).")] string to)
        => _people.PublishRosterDraftsAsync(from, to, agentRunId);

    [McpServerTool]
    [Description("Approve exception-free timecards for a pay period (people.write). Only cards with no exceptions and status Open or Submitted are approved; cards with any exception are skipped and stay with a person. Optionally restrict to specific timecard ids. Returns {approved}. Never use to approve or reject exceptions. Hosted agents may only call this in FullyAutonomous mode.")]
    public Task<string> approve_clean_timecards(
        [Description("Pay period id (from get_people_overview currentPayPeriod).")] int payPeriodId,
        [Description("Optional timecard ids to restrict the approval to.")] long[]? timecardIds = null)
        => _people.ApproveCleanTimecardsAsync(payPeriodId, timecardIds);
}
