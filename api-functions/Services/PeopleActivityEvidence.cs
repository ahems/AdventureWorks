using System.Text.Json;

namespace api_functions.Services;

/// <summary>
/// Projects public evidence from hosted people agent responses with the shared
/// <see cref="ManufacturingActivityEvidence"/> projection, using the HR tool whitelist.
/// </summary>
public static class PeopleActivityEvidence
{
    public static readonly IReadOnlySet<string> ReadTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_people_overview", "search_employees", "get_employee_profile", "get_org_chart",
        "get_timecard_exceptions", "get_time_off_calendar", "get_staffing_coverage",
        "get_qualified_available_staff", "get_recruiting_pipeline", "get_compensation_summary",
        "get_payroll_summary", "get_finance_overview", "get_manufacturing_workforce",
    };

    /// <summary>Bounded HR write tools; pay changes and time-off decisions are human-only and excluded.</summary>
    public static readonly IReadOnlySet<string> ActionTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "draft_roster_assignments", "publish_roster_drafts", "approve_clean_timecards",
    };

    public static readonly IReadOnlySet<string> SafeResponseTools =
        new HashSet<string>(ReadTools.Concat(ActionTools), StringComparer.Ordinal);

    /// <summary>Aggregate and identifier fields only; no names, emails, protected attributes or individual pay.</summary>
    public static readonly IReadOnlySet<string> SafeFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "departmentId", "shiftId", "locationId", "rosterId", "timecardId", "requestId", "payPeriodId",
        "workDate", "from", "to", "required", "rostered", "draft", "available", "onLeave", "gaps", "status",
        "headcount", "hourly", "salaried", "openExceptions", "pendingTimeOff", "uncoveredShiftsNext7",
        "total", "clean", "exceptions", "approved", "pending", "published", "created", "rejected", "count",
        "regularHours", "overtimeHours", "weekHours", "consecutiveDays", "restOk", "eligible",
        "qualificationLevel", "alreadyRostered", "suppressed", "items", "cells", "value",
    };

    public static (string Evidence, string Metrics) Extract(JsonElement root) =>
        ManufacturingActivityEvidence.Extract(root, SafeResponseTools, SafeFields);
}
