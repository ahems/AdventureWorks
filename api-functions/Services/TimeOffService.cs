using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

internal sealed class TimeOffRow
{
    public int RequestID { get; set; }
    public int BusinessEntityID { get; set; }
    public string? FullName { get; set; }
    public string? Department { get; set; }
    public string Type { get; set; } = "";
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public decimal Hours { get; set; }
    public string Status { get; set; } = "";
    public DateTime? RequestedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? Note { get; set; }
    public int VacationHours { get; set; }
    public int SickLeaveHours { get; set; }
    public int RosterConflicts { get; set; }

    public TimeOffDto ToDto()
    {
        decimal? balance = Type switch
        {
            "Vacation" => VacationHours,
            "Sick" => SickLeaveHours,
            _ => null,
        };
        if (balance != null && Status == "Pending")
            balance -= Hours;
        return new TimeOffDto(RequestID, BusinessEntityID, FullName ?? $"Employee {BusinessEntityID}", Department, Type,
            PeopleFormat.Date(StartDate), PeopleFormat.Date(EndDate), Hours, Status, RequestedAt, DecidedBy, DecidedAt, Note,
            balance, RosterConflicts);
    }
}

/// <summary>Time-off requests: list, create and decide (balance deduction happens in People.usp_DecideTimeOff).</summary>
public class TimeOffService : PeopleServiceBase
{
    public static readonly string[] Types = ["Vacation", "Sick", "Unpaid"];
    public static readonly string[] Statuses = ["Pending", "Approved", "Rejected", "Cancelled"];
    public const int MaxNoteLength = 400;

    private readonly StaffingCoverageService? _coverage;
    private readonly IPeopleAgentEnqueuer _enqueuer;

    public TimeOffService(string connectionString, WebPubSubService? webPubSub, StaffingCoverageService? coverage,
        IPeopleAgentEnqueuer? enqueuer, ILogger<TimeOffService> logger)
        : base(connectionString, webPubSub, logger)
    {
        _coverage = coverage;
        _enqueuer = enqueuer ?? new NoOpPeopleAgentEnqueuer();
    }

    private const string Select = """
        SELECT t.RequestID, t.BusinessEntityID, d.FullName, d.Department, t.Type, t.StartDate, t.EndDate, t.Hours, t.Status,
               t.RequestedAt, t.DecidedBy, t.DecidedAt, t.Note, CAST(e.VacationHours AS int) AS VacationHours,
               CAST(e.SickLeaveHours AS int) AS SickLeaveHours,
               (SELECT COUNT(*) FROM People.RosterAssignment r
                WHERE r.BusinessEntityID = t.BusinessEntityID AND r.Status <> 'Cancelled'
                  AND r.WorkDate BETWEEN t.StartDate AND t.EndDate) AS RosterConflicts
        FROM People.TimeOffRequest t
        JOIN HumanResources.Employee e ON e.BusinessEntityID = t.BusinessEntityID
        LEFT JOIN HumanResources.vEmployeeDirectory d ON d.BusinessEntityID = t.BusinessEntityID
        """;

    // Raw string literals drop their final newline, so the filter starts on its own line.
    internal static readonly string ListSql = "SELECT TOP (500) * FROM (" + Select + "\n" + """
        WHERE (@status IS NULL OR t.Status = @status)
          AND (@from IS NULL OR t.EndDate >= @from)
          AND (@to IS NULL OR t.StartDate <= @to)
        ) q ORDER BY CASE WHEN q.Status = 'Pending' THEN 0 ELSE 1 END, q.StartDate, q.RequestID
        """;

    public async Task<IReadOnlyList<TimeOffDto>> ListAsync(string? status, DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        if (status != null && !Statuses.Contains(status, StringComparer.OrdinalIgnoreCase))
            throw new PeopleValidationException($"status must be one of: {string.Join(", ", Statuses)}.");
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<TimeOffRow>(new CommandDefinition(ListSql,
            new { status, from = from?.Date, to = to?.Date }, cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<TimeOffDto> CreateAsync(int businessEntityId, string? type, DateTime? startDate, DateTime? endDate,
        decimal? hours, string? note, string user, CancellationToken ct = default)
    {
        var normalisedType = Types.FirstOrDefault(t => string.Equals(t, type?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new PeopleValidationException("type must be Vacation, Sick or Unpaid.");
        if (startDate is not { } start || endDate is not { } end || end.Date < start.Date)
            throw new PeopleValidationException("startDate and endDate are required and endDate must not precede startDate.");
        if ((end.Date - start.Date).TotalDays > 60)
            throw new PeopleValidationException("A request may cover at most 60 days.");
        var requestHours = hours ?? PayrollCalculator.StandardHours(start, end);
        if (requestHours <= 0 || requestHours > 480)
            throw new PeopleValidationException("hours must be between 0 and 480.");
        if (note is { Length: > MaxNoteLength })
            throw new PeopleValidationException($"note is at most {MaxNoteLength} characters.");

        await using var conn = await OpenAsync(ct);
        try
        {
            var id = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                INSERT INTO People.TimeOffRequest (BusinessEntityID, Type, StartDate, EndDate, Hours, Status, RequestedAt, Note, ModifiedDate)
                OUTPUT INSERTED.RequestID
                SELECT @businessEntityId, @type, @start, @end, @hours, 'Pending', SYSUTCDATETIME(), @note, SYSUTCDATETIME()
                FROM HumanResources.Employee WHERE BusinessEntityID = @businessEntityId AND CurrentFlag = 1
                """, new { businessEntityId, type = normalisedType, start = start.Date, end = end.Date, hours = requestHours, note = note?.Trim() },
                cancellationToken: ct));
            if (id == 0)
                throw new PeopleValidationException($"Employee {businessEntityId} is not a current employee.", notFound: true);
            Logger.LogInformation("[People] Time-off request {RequestId} created by {User}.", id, user);
            await PublishPeopleChangedAsync();
            return await GetAsync(conn, id, ct);
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            throw new PeopleValidationException("Time-off request violates a database constraint.");
        }
    }

    public async Task<TimeOffDto> DecideAsync(int requestId, string? decision, string? note, string user, CancellationToken ct = default)
    {
        var normalised = decision?.Trim().ToLowerInvariant() switch
        {
            "approve" or "approved" => "Approved",
            "reject" or "rejected" => "Rejected",
            _ => throw new PeopleValidationException("decision must be approve or reject."),
        };
        if (note is { Length: > MaxNoteLength })
            throw new PeopleValidationException($"note is at most {MaxNoteLength} characters.");

        await using var conn = await OpenAsync(ct);
        var current = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Status FROM People.TimeOffRequest WHERE RequestID = @requestId", new { requestId }, cancellationToken: ct))
            ?? throw new PeopleValidationException("Time-off request not found.", notFound: true);
        if (current != "Pending")
            throw new PeopleValidationException($"Request is already {current}.", conflict: true);

        try
        {
            await conn.ExecuteAsync(new CommandDefinition("People.usp_DecideTimeOff",
                new { RequestID = requestId, Decision = normalised, DecidedBy = Actor(user), Note = note?.Trim() },
                commandType: System.Data.CommandType.StoredProcedure, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number == 51200)
        {
            throw new PeopleValidationException("Approving this request would breach the employee's leave balance.", conflict: true);
        }
        catch (SqlException ex) when (ex.Number is >= 50000 and < 60000)
        {
            throw new PeopleValidationException(ex.Message, conflict: true);
        }

        Logger.LogInformation("[People] Time-off request {RequestId} {Decision} by {User}.", requestId, normalised, user);
        await PublishPeopleChangedAsync();
        if (normalised == "Approved")
        {
            WorkforceRosterOverlay.Invalidate();
            if (_coverage != null)
            {
                try
                {
                    await _coverage.DetectAndEnqueueAsync(_enqueuer, null, ct);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "[People] Coverage check after leave approval failed (advisory).");
                }
            }
        }
        return await GetAsync(conn, requestId, ct);
    }

    private static async Task<TimeOffDto> GetAsync(SqlConnection conn, int requestId, CancellationToken ct) =>
        (await conn.QuerySingleAsync<TimeOffRow>(new CommandDefinition(Select + " WHERE t.RequestID = @requestId",
            new { requestId }, cancellationToken: ct))).ToDto();
}
