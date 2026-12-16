using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AdventureWorks.Services;

/// <summary>
/// Calls the api-functions People (HR) routes (<c>/api/people/*</c>) on behalf of MCP tools.
/// Every response is returned as JSON text for the model with protected personal attributes removed;
/// failures return a short error object.
/// </summary>
public class PeopleService
{
    /// <summary>Maximum roster drafts accepted by one <c>draft_roster_assignments</c> call.</summary>
    public const int MaxRosterDrafts = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Protected or identifying attributes that must never reach a model, at any depth.
    private static readonly HashSet<string> ProtectedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "sensitive", "nationalId", "nationalIdNumber", "nationalIdMasked", "birthDate",
        "maritalStatus", "gender",
    };

    private readonly HttpClient _http;

    public PeopleService(HttpClient http) => _http = http;

    public Task<string> GetOverviewAsync() => GetAsync("api/people/overview");

    public Task<string> SearchEmployeesAsync(
        string? search, int? departmentId, int? shiftId, string? type, bool current, int first, string? after) =>
        GetAsync("api/people/employees" + FinanceService.Query(
            ("search", search), ("departmentId", departmentId?.ToString()), ("shiftId", shiftId?.ToString()),
            ("type", type), ("current", current ? "true" : "false"),
            ("first", Math.Clamp(first, 1, 100).ToString()), ("after", after)));

    public async Task<string> GetEmployeeProfileAsync(int businessEntityId) =>
        CompactProfile(await GetAsync($"api/people/employees/{businessEntityId}"));

    /// <summary>Recent timecards kept in an agent-facing employee profile.</summary>
    internal const int ProfileRecentTimecards = 5;

    /// <summary>Coverage cells returned to an agent; the largest shortfalls come first.</summary>
    internal const int MaxCoverageCells = 15;

    /// <summary>Eligible candidates returned to an agent for one roster cell.</summary>
    internal const int MaxEligibleCandidates = 10;

    private static readonly string[] ProfileTimecardFields =
        ["timecardId", "workDate", "shift", "regularHours", "overtimeHours", "exceptions", "status"];

    private static readonly string[] CandidateFields =
        ["businessEntityId", "qualificationLevel", "currentShiftId", "weekHours", "consecutiveDays"];

    /// <summary>
    /// Trims a profile's recent timecards to the latest few with only the attendance fields. The
    /// tool output is resent on every model turn, so full timecards exhaust the agents' token budget.
    /// </summary>
    internal static string CompactProfile(string body)
    {
        if (TryParse(body) is not JsonObject obj || obj["recentTimecards"] is not JsonArray cards) return body;
        obj["recentTimecards"] = new JsonArray(cards.Take(ProfileRecentTimecards)
            .Select(card => (JsonNode)Pick(card, ProfileTimecardFields)).ToArray());
        return obj.ToJsonString();
    }

    private static JsonObject Pick(JsonNode? source, IEnumerable<string> fields)
    {
        var result = new JsonObject();
        if (source is JsonObject obj)
            foreach (var field in fields)
                if (obj[field] is { } value)
                    result[field] = value.DeepClone();
        return result;
    }

    public Task<string> GetOrgChartAsync(int? rootId) =>
        GetAsync("api/people/org-chart" + FinanceService.Query(("rootId", rootId?.ToString())));

    private static readonly string[] TimecardExceptionFields =
        ["timecardId", "businessEntityId", "workDate", "shift", "department", "locationName", "regularHours",
         "overtimeHours", "operationHours", "exceptions", "status"];

    public async Task<string> GetTimecardExceptionsAsync(
        int? payPeriodId, string? exceptionCode, string? status, int? departmentId, int first, string? after) =>
        CompactTimecards(await GetAsync("api/people/timecards" + FinanceService.Query(
            ("payPeriodId", payPeriodId?.ToString()),
            ("status", status),
            ("exception", string.IsNullOrWhiteSpace(exceptionCode) ? "any" : exceptionCode),
            ("departmentId", departmentId?.ToString()),
            ("first", Math.Clamp(first, 1, 200).ToString()), ("after", after))));

    /// <summary>Keeps only the attendance fields of each timecard row (no names, clock times or decision audit).</summary>
    internal static string CompactTimecards(string body)
    {
        if (TryParse(body) is not JsonObject obj || obj["items"] is not JsonArray items) return body;
        obj["items"] = new JsonArray(items.Select(item => (JsonNode)Pick(item, TimecardExceptionFields)).ToArray());
        return obj.ToJsonString();
    }

    public Task<string> GetTimeOffCalendarAsync(string? status, string? from, string? to) =>
        GetAsync("api/people/time-off" + FinanceService.Query(("status", status), ("from", from), ("to", to)));

    /// <summary>Largest gap cells that get embedded candidates when coverage is asked for them.</summary>
    internal const int CandidateGapCells = 4;

    /// <summary>Eligible candidates embedded per gap cell.</summary>
    internal const int EmbeddedCandidates = 4;

    public async Task<string> GetStaffingCoverageAsync(string? from, string? to, string? status = null,
        bool includeCandidates = false)
    {
        var body = FilterCoverage(
            await GetAsync("api/people/staffing/coverage" + FinanceService.Query(("from", from), ("to", to))), status);
        if (!includeCandidates || TryParse(body) is not JsonObject obj || obj["cells"] is not JsonArray cells)
            return body;

        // One tool call instead of one per gap: every extra model turn resends the whole context.
        var gaps = cells.OfType<JsonObject>()
            .Where(c => string.Equals(c["status"]?.GetValue<string>(), "gap", StringComparison.OrdinalIgnoreCase))
            .Take(CandidateGapCells).ToList();
        var lists = await Task.WhenAll(gaps.Select(cell => GetQualifiedAvailableStaffAsync(
            cell["workDate"]?.GetValue<string>() ?? "", Number(cell, "shiftId"), Number(cell, "departmentId"),
            cell["locationId"] is JsonValue loc && loc.TryGetValue<int>(out var id) ? id : null)));
        for (var i = 0; i < gaps.Count; i++)
        {
            if (TryParse(lists[i]) is not JsonObject list) continue;
            if (list["items"] is JsonArray items)
                list["items"] = new JsonArray(items.Take(EmbeddedCandidates).Select(item => item!.DeepClone()).ToArray());
            gaps[i]["candidates"] = list;
        }
        return obj.ToJsonString();
    }

    /// <summary>
    /// Keeps only the coverage cells with the requested status ('gap' by default, or 'ok', 'over',
    /// 'all'), largest shortfall or surplus first and capped at <see cref="MaxCoverageCells"/>. A full
    /// grid is large enough to exhaust the hosted agents' model budget.
    /// </summary>
    internal static string FilterCoverage(string body, string? status)
    {
        var wanted = string.IsNullOrWhiteSpace(status) ? "gap" : status.Trim().ToLowerInvariant();
        if (TryParse(body) is not JsonObject obj || obj["cells"] is not JsonArray cells) return body;

        var matching = cells.Where(cell => wanted == "all" ||
                string.Equals(cell?["status"]?.GetValue<string>(), wanted, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(cell => Math.Abs(Number(cell, "required") - Number(cell, "rostered") - Number(cell, "draft")))
            .ToList();
        obj["totalCells"] = cells.Count;
        obj["statusFilter"] = wanted;
        obj["matchingCells"] = matching.Count;
        obj["omittedCells"] = Math.Max(0, matching.Count - MaxCoverageCells);
        obj["cells"] = new JsonArray(matching.Take(MaxCoverageCells).Select(cell => cell!.DeepClone()).ToArray());
        return obj.ToJsonString();
    }

    private static int Number(JsonNode? node, string field) =>
        node?[field] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    public async Task<string> GetQualifiedAvailableStaffAsync(string workDate, int shiftId, int departmentId, int? locationId) =>
        CompactCandidates(await GetAsync("api/people/staffing/candidates" + FinanceService.Query(
            ("workDate", workDate), ("shiftId", shiftId.ToString()), ("departmentId", departmentId.ToString()),
            ("locationId", locationId?.ToString()))));

    /// <summary>
    /// Keeps the best eligible candidates (Functions already ranks them) with only the fields needed to
    /// draft them, and replaces ineligible people with counts per reason.
    /// </summary>
    internal static string CompactCandidates(string body)
    {
        if (TryParse(body) is not JsonObject obj || obj["items"] is not JsonArray items) return body;
        var eligible = items.Where(i => i?["eligible"] is JsonValue v && v.TryGetValue<bool>(out var e) && e).ToList();
        var reasons = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items.Except(eligible))
            if (item?["reasons"] is JsonArray list)
                foreach (var reason in list.OfType<JsonValue>())
                    if (reason.TryGetValue<string>(out var text))
                        reasons[text] = reasons.GetValueOrDefault(text) + 1;

        obj["items"] = new JsonArray(eligible.Take(MaxEligibleCandidates)
            .Select(item => (JsonNode)Pick(item, CandidateFields)).ToArray());
        obj["candidatesChecked"] = items.Count;
        obj["eligibleCount"] = eligible.Count;
        obj["ineligibleReasons"] = new JsonObject(reasons.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)r.Value)));
        return obj.ToJsonString();
    }

    public Task<string> GetRecruitingPipelineAsync(int? jobCandidateId) =>
        GetAsync(jobCandidateId is { } id ? $"api/people/recruiting/candidates/{id}" : "api/people/recruiting/candidates");

    public Task<string> GetCompensationSummaryAsync() => GetAsync("api/people/compensation/summary");

    /// <summary>
    /// Creates one Draft (Source AI) roster row per item through the validated Functions route and
    /// reports which were created and which were rejected (with the route's reasons).
    /// </summary>
    public async Task<string> DraftRosterAssignmentsAsync(
        IReadOnlyList<RosterDraftRequest>? assignments, string agentRunId, string? proposalId)
    {
        if (string.IsNullOrWhiteSpace(agentRunId))
            return JsonSerializer.Serialize(new { error = "agentRunId is required." });
        if (assignments is null || assignments.Count == 0)
            return JsonSerializer.Serialize(new { error = "Provide at least one roster assignment." });
        if (assignments.Count > MaxRosterDrafts)
            return JsonSerializer.Serialize(new
            {
                error = $"At most {MaxRosterDrafts} roster assignments can be drafted per call; split the request.",
            });

        var created = new List<JsonNode?>();
        var rejected = new List<object>();
        for (var index = 0; index < assignments.Count; index++)
        {
            var item = assignments[index];
            using var resp = await _http.PostAsJsonAsync("api/people/roster/assignments", new
            {
                action = "create",
                businessEntityId = item.BusinessEntityId,
                workDate = item.WorkDate,
                shiftId = item.ShiftId,
                departmentId = item.DepartmentId,
                locationId = item.LocationId,
                source = "AI",
                agentRunId,
                proposalId,
            }, Json);
            var text = await resp.Content.ReadAsStringAsync();
            if (resp.IsSuccessStatusCode && TryParse(text) is { } node)
            {
                created.Add(Sanitize(node));
                continue;
            }

            var (error, reasons) = ReadRejection(resp, text);
            rejected.Add(new
            {
                index,
                businessEntityId = item.BusinessEntityId,
                workDate = item.WorkDate,
                shiftId = item.ShiftId,
                departmentId = item.DepartmentId,
                locationId = item.LocationId,
                error,
                reasons,
            });
        }

        return JsonSerializer.Serialize(new
        {
            requested = assignments.Count,
            createdCount = created.Count,
            rejectedCount = rejected.Count,
            created,
            rejected,
        }, Json);
    }

    public Task<string> PublishRosterDraftsAsync(string from, string to, string agentRunId) =>
        PostAsync("api/people/roster/publish", new { from, to, onlySource = "AI", agentRunId });

    public Task<string> ApproveCleanTimecardsAsync(int payPeriodId, IReadOnlyList<long>? timecardIds) =>
        PostAsync("api/people/timecards/approve-clean",
            new { payPeriodId, timecardIds = timecardIds is { Count: > 0 } ? timecardIds : null });

    /// <summary>
    /// Removes protected attributes (the profile's <c>sensitive</c> block, national ID, birth date,
    /// marital status and gender) from a JSON response at every depth.
    /// </summary>
    internal static string StripProtected(string json) =>
        TryParse(json) is { } node
            ? Sanitize(node)!.ToJsonString()
            : JsonSerializer.Serialize(new { error = "People API returned a response that is not JSON." });

    private static JsonNode? Sanitize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).Where(ProtectedProperties.Contains).ToList())
                    obj.Remove(key);
                foreach (var child in obj.Select(p => p.Value).ToList())
                    Sanitize(child);
                break;
            case JsonArray array:
                foreach (var child in array)
                    Sanitize(child);
                break;
        }
        return node;
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (string Error, string[] Reasons) ReadRejection(HttpResponseMessage resp, string text)
    {
        var error = $"People API returned {(int)resp.StatusCode}.";
        var reasons = Array.Empty<string>();
        if (TryParse(text) is JsonObject body)
        {
            if (body["error"] is JsonValue message && message.TryGetValue<string>(out var value) &&
                !string.IsNullOrWhiteSpace(value))
                error = value.Length > 300 ? value[..300] : value;
            if (body["reasons"] is JsonArray list)
                reasons = list.OfType<JsonValue>()
                    .Select(v => v.TryGetValue<string>(out var reason) ? reason : null)
                    .Where(reason => !string.IsNullOrWhiteSpace(reason))
                    .Select(reason => reason!.Length > 200 ? reason[..200] : reason)
                    .Take(10).ToArray();
        }
        return (error, reasons);
    }

    private async Task<string> PostAsync(string url, object body)
    {
        using var resp = await _http.PostAsJsonAsync(url, body, Json);
        var text = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? StripProtected(text) : Error(resp, text);
    }

    private async Task<string> GetAsync(string url)
    {
        using var resp = await _http.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? StripProtected(body) : Error(resp, body);
    }

    private static string Error(HttpResponseMessage resp, string body)
    {
        var (error, reasons) = ReadRejection(resp, body);
        return JsonSerializer.Serialize(new { error, status = (int)resp.StatusCode, reasons });
    }
}

/// <summary>One roster draft requested through <c>draft_roster_assignments</c>.</summary>
public sealed record RosterDraftRequest(
    [property: System.ComponentModel.Description("BusinessEntityID of the employee to roster.")] int BusinessEntityId,
    [property: System.ComponentModel.Description("Work date as yyyy-MM-dd.")] string WorkDate,
    [property: System.ComponentModel.Description("HumanResources.Shift ShiftID (1 Day, 2 Evening, 3 Night).")] int ShiftId,
    [property: System.ComponentModel.Description("HumanResources.Department DepartmentID the shift is worked in.")] int DepartmentId,
    [property: System.ComponentModel.Description("Optional Production.Location LocationID (work centre) for manufacturing cover.")] int? LocationId = null);
