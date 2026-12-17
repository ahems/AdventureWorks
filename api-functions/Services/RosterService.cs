using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record RosterAssignmentRequest(
    string? Action = "create", long? RosterId = null, int? BusinessEntityId = null, DateTime? WorkDate = null,
    int? ShiftId = null, int? DepartmentId = null, int? LocationId = null, string? Source = null,
    string? AgentRunId = null, string? ProposalId = null);

public sealed record RosterRejection(int Index, int? BusinessEntityId, string? WorkDate, string Error, IReadOnlyList<string> Reasons);

public sealed record RosterBatchResult(IReadOnlyList<RosterAssignmentDto> Created, IReadOnlyList<RosterRejection> Rejected);

public sealed record ManufacturingRosterItem(int BusinessEntityId, string FullName, int ShiftId, string? Shift, int? LocationId,
    string? LocationName, string Status);

public sealed record ManufacturingCoverageRow(int? LocationId, string? LocationName, int ShiftId, string? Shift, int DepartmentId,
    string? Department, int Required, int Rostered, string Status);

/// <summary>Manufacturing view of a day's roster. Deliberately carries no pay, leave type or personal data.</summary>
public sealed record ManufacturingRoster(string Date, IReadOnlyList<ManufacturingRosterItem> Items,
    IReadOnlyList<ManufacturingCoverageRow> Coverage);

internal sealed class ManufacturingRosterItemRow
{
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public int ShiftID { get; set; }
    public string? Shift { get; set; }
    public int? LocationID { get; set; }
    public string? LocationName { get; set; }
    public string Status { get; set; } = "";
}

/// <summary>Roster reads and validated Draft/Published edits for People.RosterAssignment.</summary>
public class RosterService : PeopleServiceBase
{
    public const int MaxBatch = 200;
    public const int MaxRangeDays = 31;

    private readonly StaffingCoverageService? _coverage;
    private readonly IPeopleAgentEnqueuer _enqueuer;

    public RosterService(string connectionString, WebPubSubService? webPubSub, StaffingCoverageService? coverage,
        IPeopleAgentEnqueuer? enqueuer, ILogger<RosterService> logger)
        : base(connectionString, webPubSub, logger)
    {
        _coverage = coverage;
        _enqueuer = enqueuer ?? new NoOpPeopleAgentEnqueuer();
    }

    public async Task<IReadOnlyList<RosterAssignmentDto>> ListAsync(DateTime from, DateTime to, int? departmentId, int? locationId,
        CancellationToken ct = default)
    {
        if (to < from) (from, to) = (to, from);
        if ((to - from).TotalDays >= MaxRangeDays) to = from.AddDays(MaxRangeDays - 1);
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<RosterRow>(new CommandDefinition(PeopleSql.RosterSelect + """

            WHERE r.WorkDate BETWEEN @from AND @to AND r.Status <> 'Cancelled'
              AND (@departmentId IS NULL OR r.DepartmentID = @departmentId)
              AND (@locationId IS NULL OR r.LocationID = @locationId)
            ORDER BY r.WorkDate, r.ShiftID, r.LocationID, d.FullName
            """, new { from = from.Date, to = to.Date, departmentId, locationId }, cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>
    /// HTTP entry point: create, move or cancel a single assignment. Throws
    /// <see cref="PeopleValidationException"/> with roster rule reasons on failure.
    /// </summary>
    public async Task<RosterAssignmentDto> ApplyAsync(RosterAssignmentRequest request, string user, CancellationToken ct = default)
    {
        var action = (request.Action ?? "create").Trim().ToLowerInvariant();
        RosterAssignmentDto result;
        bool touchesPublished;
        switch (action)
        {
            case "create":
                var source = NormaliseSource(request.Source);
                result = await CreateOneAsync(request, source, request.AgentRunId, request.ProposalId, user, ct);
                touchesPublished = false;
                break;
            case "move":
                (result, touchesPublished) = await MoveAsync(request, user, ct);
                break;
            case "cancel":
                (result, touchesPublished) = await CancelAsync(request, user, ct);
                break;
            default:
                throw new PeopleValidationException("action must be create, move or cancel.");
        }

        await AfterWriteAsync(touchesPublished, ct);
        return result;
    }

    /// <summary>
    /// Creates Draft assignments in bulk (used by the AI HR Assistant). Each request is validated
    /// independently; invalid ones are returned in <see cref="RosterBatchResult.Rejected"/>.
    /// </summary>
    public async Task<RosterBatchResult> CreateAssignmentsAsync(IReadOnlyList<RosterAssignmentRequest> requests, string source,
        string? agentRunId, string? proposalId, string user, CancellationToken ct = default)
    {
        if (requests.Count > MaxBatch)
            throw new PeopleValidationException($"At most {MaxBatch} assignments per request.");
        source = NormaliseSource(source);
        var created = new List<RosterAssignmentDto>();
        var rejected = new List<RosterRejection>();
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            try
            {
                created.Add(await CreateOneAsync(request, source, agentRunId ?? request.AgentRunId,
                    proposalId ?? request.ProposalId, user, ct));
            }
            catch (PeopleValidationException ex)
            {
                rejected.Add(new RosterRejection(i, request.BusinessEntityId, PeopleFormat.Date(request.WorkDate), ex.Message, ex.Reasons));
            }
        }
        if (created.Count > 0)
            await AfterWriteAsync(false, ct);
        return new RosterBatchResult(created, rejected);
    }

    /// <summary>
    /// Publishes Draft assignments in [from, to], optionally only those from a given source / agent run.
    /// Emits <c>roster-published</c>, refreshes the workforce overlay and re-checks coverage.
    /// </summary>
    public async Task<int> PublishAsync(DateTime from, DateTime to, string? onlySource, string? agentRunId, string user,
        CancellationToken ct = default)
    {
        if (to < from) (from, to) = (to, from);
        if ((to - from).TotalDays >= MaxRangeDays)
            throw new PeopleValidationException($"Publish at most {MaxRangeDays} days at a time.");
        var source = string.IsNullOrWhiteSpace(onlySource) ? null : NormaliseSource(onlySource);

        await using var conn = await OpenAsync(ct);
        var published = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE People.RosterAssignment
            SET Status = 'Published', PublishedBy = @user, PublishedAt = SYSUTCDATETIME(), ModifiedDate = SYSUTCDATETIME()
            WHERE Status = 'Draft' AND WorkDate BETWEEN @from AND @to
              AND (@source IS NULL OR Source = @source)
              AND (@agentRunId IS NULL OR AgentRunID = @agentRunId)
            """, new { from = from.Date, to = to.Date, source, agentRunId, user = Actor(user) }, cancellationToken: ct));

        Logger.LogInformation("[People] Published {Count} roster assignment(s) {From:d}–{To:d} by {User}.", published, from, to, user);
        if (published > 0)
        {
            WorkforceRosterOverlay.Invalidate();
            await PublishRosterPublishedAsync();
            await PublishPeopleChangedAsync();
            await CheckCoverageAsync(ct);
        }
        return published;
    }

    private async Task<RosterAssignmentDto> CreateOneAsync(RosterAssignmentRequest request, string source, string? agentRunId,
        string? proposalId, string user, CancellationToken ct)
    {
        if (request.BusinessEntityId is not { } beid || request.WorkDate is not { } workDateValue)
            throw new PeopleValidationException("businessEntityId and workDate are required.");
        var workDate = workDateValue.Date;
        if (workDate < DateTime.UtcNow.Date.AddDays(-1) || workDate > DateTime.UtcNow.Date.AddDays(60))
            throw new PeopleValidationException("workDate must be between yesterday and 60 days ahead.");
        if (agentRunId is { Length: > 64 } || proposalId is { Length: > 64 })
            throw new PeopleValidationException("agentRunId and proposalId are at most 64 characters.");

        await using var conn = await OpenAsync(ct);
        var current = await conn.QuerySingleOrDefaultAsync<PoolRow>(new CommandDefinition("""
            SELECT a.BusinessEntityID, CAST(a.DepartmentID AS int) AS DepartmentID, CAST(a.ShiftID AS int) AS ShiftID
            FROM People.vCurrentAssignment a JOIN HumanResources.Employee e ON e.BusinessEntityID = a.BusinessEntityID
            WHERE a.BusinessEntityID = @beid AND e.CurrentFlag = 1
            """, new { beid }, cancellationToken: ct))
            ?? throw new PeopleValidationException($"Employee {beid} is not a current employee.", notFound: true);

        var departmentId = request.DepartmentId ?? current.DepartmentID;
        var shiftId = request.ShiftId ?? current.ShiftID;
        await ValidateAsync(conn, beid, workDate, shiftId, request.LocationId, excludeRosterId: null, ct);

        try
        {
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO People.RosterAssignment
                    (WorkDate, ShiftID, DepartmentID, LocationID, BusinessEntityID, Status, Source, AgentRunID, ProposalID,
                     CreatedBy, CreatedAt, ModifiedDate)
                OUTPUT INSERTED.RosterID
                VALUES (@workDate, @shiftId, @departmentId, @locationId, @beid, 'Draft', @source, @agentRunId, @proposalId,
                        @user, SYSUTCDATETIME(), SYSUTCDATETIME())
                """, new { workDate, shiftId, departmentId, locationId = request.LocationId, beid, source, agentRunId, proposalId, user = Actor(user) },
                cancellationToken: ct));
            return await GetAsync(conn, id, ct);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PeopleValidationException("Employee is already rostered on that date.", [RosterReasons.DoubleBooking]);
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            throw new PeopleValidationException("Unknown department, shift or location.");
        }
    }

    private async Task<(RosterAssignmentDto, bool)> MoveAsync(RosterAssignmentRequest request, string user, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var existing = await LoadForChangeAsync(conn, request.RosterId, ct);
        var workDate = (request.WorkDate ?? existing.WorkDate).Date;
        var shiftId = request.ShiftId ?? existing.ShiftID;
        var locationId = request.LocationId ?? existing.LocationID;
        var departmentId = request.DepartmentId ?? existing.DepartmentID;
        await ValidateAsync(conn, existing.BusinessEntityID, workDate, shiftId, locationId, existing.RosterID, ct);
        try
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE People.RosterAssignment
                SET WorkDate = @workDate, ShiftID = @shiftId, LocationID = @locationId, DepartmentID = @departmentId,
                    ModifiedDate = SYSUTCDATETIME()
                WHERE RosterID = @id
                """, new { id = existing.RosterID, workDate, shiftId, locationId, departmentId }, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new PeopleValidationException("Employee is already rostered on that date.", [RosterReasons.DoubleBooking]);
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            throw new PeopleValidationException("Unknown department, shift or location.");
        }
        Logger.LogInformation("[People] Roster {RosterId} moved by {User}.", existing.RosterID, user);
        return (await GetAsync(conn, existing.RosterID, ct), existing.Status == "Published");
    }

    private async Task<(RosterAssignmentDto, bool)> CancelAsync(RosterAssignmentRequest request, string user, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        var existing = await LoadForChangeAsync(conn, request.RosterId, ct);
        await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE People.RosterAssignment SET Status = 'Cancelled', ModifiedDate = SYSUTCDATETIME() WHERE RosterID = @id",
            new { id = existing.RosterID }, cancellationToken: ct));
        Logger.LogInformation("[People] Roster {RosterId} cancelled by {User}.", existing.RosterID, user);
        return (await GetAsync(conn, existing.RosterID, ct), existing.Status == "Published");
    }

    private static async Task<RosterRow> LoadForChangeAsync(SqlConnection conn, long? rosterId, CancellationToken ct)
    {
        if (rosterId is not { } id)
            throw new PeopleValidationException("rosterId is required.");
        var row = await conn.QuerySingleOrDefaultAsync<RosterRow>(new CommandDefinition(
            PeopleSql.RosterSelect + " WHERE r.RosterID = @id", new { id }, cancellationToken: ct))
            ?? throw new PeopleValidationException("Roster assignment not found.", notFound: true);
        if (row.Status == "Cancelled")
            throw new PeopleValidationException("Roster assignment is cancelled.", conflict: true);
        return row;
    }

    private static async Task ValidateAsync(SqlConnection conn, int beid, DateTime workDate, int shiftId, int? locationId,
        long? excludeRosterId, CancellationToken ct)
    {
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition("""
            SELECT BusinessEntityID, WorkDate, CAST(ShiftID AS int) AS ShiftID, RosterID FROM People.RosterAssignment
            WHERE BusinessEntityID = @beid AND Status <> 'Cancelled'
              AND WorkDate BETWEEN DATEADD(day, -7, @workDate) AND DATEADD(day, 7, @workDate)
              AND (@excludeRosterId IS NULL OR RosterID <> @excludeRosterId);
            SELECT BusinessEntityID, StartDate, EndDate FROM People.TimeOffRequest
            WHERE BusinessEntityID = @beid AND Status = 'Approved' AND StartDate <= @workDate AND EndDate >= @workDate;
            SELECT CAST(LocationID AS int) FROM People.EmployeeQualification WHERE BusinessEntityID = @beid;
            """ + PeopleSql.ShiftSelect + ";",
            new { beid, workDate, excludeRosterId }, cancellationToken: ct));
        var existing = (await grid.ReadAsync<EmployeeSlotRow>()).Select(s => new RosterSlot(s.WorkDate, s.ShiftID)).ToList();
        var leave = (await grid.ReadAsync<LeaveRow>()).Select(l => new LeaveRange(l.StartDate, l.EndDate)).ToList();
        var qualified = (await grid.ReadAsync<int>()).ToList();
        var shifts = (await grid.ReadAsync<ShiftRow>()).ToDictionary(s => s.ShiftID, s => s.Window);
        if (!shifts.ContainsKey(shiftId))
            throw new PeopleValidationException($"Unknown shiftId {shiftId}.");

        var reasons = RosterRules.Validate(new RosterCheck(workDate, shiftId, locationId, locationId != null, existing, leave, qualified), shifts);
        if (reasons.Count > 0)
            throw new PeopleValidationException("Roster assignment violates staffing rules.", reasons);
    }

    private static async Task<RosterAssignmentDto> GetAsync(SqlConnection conn, long id, CancellationToken ct) =>
        (await conn.QuerySingleAsync<RosterRow>(new CommandDefinition(
            PeopleSql.RosterSelect + " WHERE r.RosterID = @id", new { id }, cancellationToken: ct))).ToDto();

    private async Task AfterWriteAsync(bool touchesPublished, CancellationToken ct)
    {
        await PublishPeopleChangedAsync();
        if (touchesPublished)
        {
            WorkforceRosterOverlay.Invalidate();
            await PublishRosterPublishedAsync();
            await CheckCoverageAsync(ct);
        }
    }

    private async Task CheckCoverageAsync(CancellationToken ct)
    {
        if (_coverage == null) return;
        try
        {
            await _coverage.DetectAndEnqueueAsync(_enqueuer, null, ct);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[People] Coverage check after roster change failed (advisory).");
        }
    }

    /// <summary>
    /// Published roster for one day at production locations, plus production-department staff on
    /// approved leave (status only) and that day's location coverage cells.
    /// </summary>
    public async Task<ManufacturingRoster> GetManufacturingRosterAsync(DateTime date, CancellationToken ct = default)
    {
        date = date.Date;
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<ManufacturingRosterItemRow>(new CommandDefinition("""
            SELECT r.BusinessEntityID, d.FullName, CAST(r.ShiftID AS int) AS ShiftID, s.Name AS Shift,
                   CAST(r.LocationID AS int) AS LocationID, l.Name AS LocationName, 'rostered' AS Status
            FROM People.RosterAssignment r
            LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = r.BusinessEntityID
            LEFT JOIN HumanResources.Shift s ON s.ShiftID = r.ShiftID
            LEFT JOIN Production.Location l ON l.LocationID = r.LocationID
            WHERE r.WorkDate = @date AND r.Status = 'Published' AND r.LocationID IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM People.TimeOffRequest o WHERE o.BusinessEntityID = r.BusinessEntityID
                              AND o.Status = 'Approved' AND @date BETWEEN o.StartDate AND o.EndDate)
            UNION ALL
            SELECT d.BusinessEntityID, d.FullName, CAST(d.ShiftID AS int), d.Shift, NULL, NULL, 'on-leave'
            FROM HumanResources.vEmployeeDirectory d
            WHERE d.CurrentFlag = 1 AND d.GroupName = N'Manufacturing'
              AND EXISTS (SELECT 1 FROM People.TimeOffRequest o WHERE o.BusinessEntityID = d.BusinessEntityID
                          AND o.Status = 'Approved' AND @date BETWEEN o.StartDate AND o.EndDate)
            """, new { date }, cancellationToken: ct));

        var items = rows
            .Select(r => new ManufacturingRosterItem(r.BusinessEntityID, r.FullName ?? $"Employee {r.BusinessEntityID}", r.ShiftID,
                r.Shift, r.LocationID, r.LocationName, r.Status))
            .OrderBy(i => i.Status).ThenBy(i => i.ShiftId).ThenBy(i => i.LocationId).ThenBy(i => i.FullName)
            .ToList();

        var coverage = new List<ManufacturingCoverageRow>();
        if (_coverage != null)
        {
            var result = await _coverage.GetCoverageAsync(date, date, ct);
            coverage.AddRange(ToManufacturingCoverage(result.Cells));
        }
        return new ManufacturingRoster(PeopleFormat.Date(date), items, coverage);
    }

    internal static IEnumerable<ManufacturingCoverageRow> ToManufacturingCoverage(IEnumerable<CoverageCell> cells) =>
        cells.Where(c => c.LocationId != null)
            .OrderBy(c => c.LocationId).ThenBy(c => c.ShiftId)
            .Select(c => new ManufacturingCoverageRow(c.LocationId, c.LocationName, c.ShiftId, c.Shift, c.DepartmentId, c.Department,
                c.Required, c.Rostered, c.Status));

    private static string NormaliseSource(string? source) =>
        (source ?? "Human").Trim().ToLowerInvariant() switch
        {
            "human" => "Human",
            "ai" => "AI",
            _ => throw new PeopleValidationException("source must be Human or AI."),
        };
}
