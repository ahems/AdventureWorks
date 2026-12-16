using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

/// <summary>An HR action the AI HR Assistant's proposal could not perform (HTTP 409/400 to the approver).</summary>
public sealed class PeopleAgentActionException(string message, bool conflict = true) : InvalidOperationException(message)
{
    public bool Conflict { get; } = conflict;
}

/// <summary>
/// The HR domain operations the AI HR Assistant orchestration needs: ID lookups for validation, a
/// PII-free description of coverage gaps for the agent message, and the executions behind approved
/// proposals. Every execution goes through the HR domain services so their rules re-validate.
/// </summary>
public interface IPeopleAgentActions
{
    /// <summary>Draft AI roster rows created by the run (the only roster IDs a run may cite).</summary>
    Task<IReadOnlySet<long>> GetRunDraftRosterIdsAsync(string runId, CancellationToken ct);

    /// <summary>The cited timecards that exist, are exception-free and still Open/Submitted.</summary>
    Task<IReadOnlySet<long>> FindCleanTimecardIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>The cited time-off requests that exist and are Pending.</summary>
    Task<IReadOnlySet<int>> FindPendingTimeOffIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>One line per uncovered cell (date, department/location/shift IDs and counts; no names).</summary>
    Task<IReadOnlyList<string>> DescribeCoverageGapsAsync(string? from, string? to, int? locationId, CancellationToken ct);

    Task<int> PublishRunDraftsAsync(string runId, IReadOnlyCollection<long> rosterIds, string actor, CancellationToken ct);
    Task<int> ApproveTimecardsAsync(IReadOnlyCollection<long> timecardIds, string actor, CancellationToken ct);
    Task DecideTimeOffAsync(int requestId, bool approve, string? note, string actor, CancellationToken ct);
    Task ApplyPayChangeAsync(int businessEntityId, decimal rate, string reason, string proposalId, string actor, CancellationToken ct);
}

/// <summary>Adapts the HR domain services (RosterService, TimekeepingService, TimeOffService, CompensationService).</summary>
public sealed class PeopleAgentActions(
    string connectionString,
    RosterService roster,
    TimekeepingService timekeeping,
    TimeOffService timeOff,
    StaffingCoverageService coverage,
    CompensationService compensation,
    ILogger<PeopleAgentActions> logger) : IPeopleAgentActions
{
    public const int MaxGapLines = 40;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task<IReadOnlySet<long>> GetRunDraftRosterIdsAsync(string runId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var ids = await conn.QueryAsync<long>(new CommandDefinition("""
            SELECT RosterID FROM People.RosterAssignment
            WHERE AgentRunID = @runId AND Source = 'AI' AND Status = 'Draft'
            """, new { runId }, cancellationToken: ct));
        return ids.ToHashSet();
    }

    public async Task<IReadOnlySet<long>> FindCleanTimecardIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return new HashSet<long>();
        await using var conn = await OpenAsync(ct);
        var found = await conn.QueryAsync<long>(new CommandDefinition("""
            SELECT TimecardID FROM People.Timecard
            WHERE TimecardID IN @ids AND ExceptionCodes IS NULL AND Status IN ('Open', 'Submitted')
            """, new { ids = ids.Distinct().ToArray() }, cancellationToken: ct));
        return found.ToHashSet();
    }

    public async Task<IReadOnlySet<int>> FindPendingTimeOffIdsAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return new HashSet<int>();
        await using var conn = await OpenAsync(ct);
        var found = await conn.QueryAsync<int>(new CommandDefinition(
            "SELECT RequestID FROM People.TimeOffRequest WHERE RequestID IN @ids AND Status = 'Pending'",
            new { ids = ids.Distinct().ToArray() }, cancellationToken: ct));
        return found.ToHashSet();
    }

    public async Task<IReadOnlyList<string>> DescribeCoverageGapsAsync(string? from, string? to, int? locationId, CancellationToken ct)
    {
        var start = PeopleFormat.ParseDate(from) ?? DateTime.UtcNow.Date;
        var end = PeopleFormat.ParseDate(to) ?? start.AddDays(6);
        var result = await coverage.GetCoverageAsync(start, end, ct);
        return result.Cells
            .Where(c => c.Status == "gap" && (locationId is null || c.LocationId == locationId))
            .Take(MaxGapLines)
            .Select(c => $"{c.WorkDate} departmentId={c.DepartmentId} locationId={c.LocationId?.ToString() ?? "-"} " +
                         $"shiftId={c.ShiftId} required={c.Required} rostered={c.Rostered} draft={c.Draft} available={c.Available}")
            .ToList();
    }

    public async Task<int> PublishRunDraftsAsync(string runId, IReadOnlyCollection<long> rosterIds, string actor, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var window = await conn.QuerySingleAsync<(DateTime? From, DateTime? To)>(new CommandDefinition("""
            SELECT MIN(WorkDate) AS [From], MAX(WorkDate) AS [To] FROM People.RosterAssignment
            WHERE AgentRunID = @runId AND Source = 'AI' AND Status = 'Draft' AND RosterID IN @ids
            """, new { runId, ids = rosterIds.Distinct().ToArray() }, cancellationToken: ct));
        if (window.From is not { } from || window.To is not { } to)
            throw new PeopleAgentActionException("The run's draft roster rows are no longer pending.");
        try
        {
            return await roster.PublishAsync(from, to, "AI", runId, actor, ct);
        }
        catch (PeopleValidationException ex)
        {
            throw new PeopleAgentActionException(ex.Message, ex.Conflict);
        }
    }

    public async Task<int> ApproveTimecardsAsync(IReadOnlyCollection<long> timecardIds, string actor, CancellationToken ct)
    {
        if (timecardIds.Count == 0) return 0;
        await using var conn = await OpenAsync(ct);
        var periods = (await conn.QueryAsync<(int PayPeriodId, long TimecardId)>(new CommandDefinition(
            "SELECT PayPeriodID, TimecardID FROM People.Timecard WHERE TimecardID IN @ids",
            new { ids = timecardIds.Distinct().ToArray() }, cancellationToken: ct)))
            .GroupBy(r => r.PayPeriodId);
        var approved = 0;
        try
        {
            foreach (var period in periods)
                approved += await timekeeping.ApproveCleanAsync(period.Key, period.Select(r => r.TimecardId).ToList(), actor, ct);
        }
        catch (PeopleValidationException ex)
        {
            throw new PeopleAgentActionException(ex.Message, ex.Conflict);
        }
        logger.LogInformation("[PeopleAgentActions] Approved {Count} clean timecard(s).", approved);
        return approved;
    }

    public async Task DecideTimeOffAsync(int requestId, bool approve, string? note, string actor, CancellationToken ct)
    {
        try
        {
            await timeOff.DecideAsync(requestId, approve ? "approve" : "reject", note, actor, ct);
        }
        catch (PeopleValidationException ex)
        {
            throw new PeopleAgentActionException(ex.Message, ex.Conflict || ex.NotFound);
        }
    }

    public async Task ApplyPayChangeAsync(int businessEntityId, decimal rate, string reason, string proposalId, string actor,
        CancellationToken ct)
    {
        try
        {
            // Keep the employee's current pay frequency; the change takes effect on the approval date.
            var history = await compensation.GetPayHistoryAsync(businessEntityId, ct)
                ?? throw new PeopleAgentActionException("Employee not found.");
            var frequency = history.Count > 0 ? history[0].PayFrequency : 1;
            await compensation.RecordPayChangeAsync(businessEntityId, rate, frequency, DateTime.UtcNow.Date,
                $"AI HR Assistant proposal: {reason}", proposalId, actor, ct);
        }
        catch (PeopleValidationException ex)
        {
            throw new PeopleAgentActionException(ex.Message, ex.Conflict || ex.NotFound);
        }
    }
}
