using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record RosterOverlayEntry(
    int BusinessEntityId, DateTime WorkDate, int ShiftId, string? ShiftName, TimeSpan ShiftStart, TimeSpan ShiftEnd,
    int? LocationId, string? LocationName);

/// <summary>Today's published roster and approved leave, as seen by the manufacturing/warehouse workforce pools.</summary>
public sealed class RosterOverlaySnapshot
{
    public static readonly RosterOverlaySnapshot Empty = new(DateTime.MinValue, [], []);

    public RosterOverlaySnapshot(DateTime date, IReadOnlyList<RosterOverlayEntry> entries, IReadOnlyCollection<int> onLeave)
    {
        Date = date.Date;
        Entries = entries;
        OnLeave = onLeave.ToHashSet();
        HasPublishedRoster = entries.Any(e => e.WorkDate.Date == Date);
    }

    public DateTime Date { get; }
    public IReadOnlyList<RosterOverlayEntry> Entries { get; }
    public IReadOnlySet<int> OnLeave { get; }

    /// <summary>True when a published roster exists for today; otherwise the pool keeps its default behaviour.</summary>
    public bool HasPublishedRoster { get; }

    /// <summary>The assignment active at <paramref name="nowUtc"/>: yesterday's overnight shift until it ends, else today's.</summary>
    public RosterOverlayEntry? ActiveFor(int businessEntityId, DateTime nowUtc)
    {
        RosterOverlayEntry? today = null;
        foreach (var entry in Entries.Where(e => e.BusinessEntityId == businessEntityId))
        {
            if (entry.WorkDate.Date == nowUtc.Date.AddDays(-1))
            {
                var window = new ShiftWindow(entry.ShiftId, entry.ShiftStart, entry.ShiftEnd);
                if (window.End <= window.Start && nowUtc < window.EndOn(entry.WorkDate))
                    return entry;
            }
            else if (entry.WorkDate.Date == nowUtc.Date)
            {
                today = entry;
            }
        }
        return today;
    }

    /// <summary>
    /// Applies the overlay to a pool member: approved leave → <c>on-leave</c>; when a roster is published,
    /// rostered workers follow the rostered shift/location and unrostered ones are <c>off-shift</c>.
    /// Returns null when the overlay does not change the default behaviour.
    /// </summary>
    public (string? Status, int? LocationId, string? LocationName)? Apply(int businessEntityId, DateTime nowUtc)
    {
        if (OnLeave.Contains(businessEntityId))
            return ("on-leave", null, null);
        if (!HasPublishedRoster)
            return null;
        var entry = ActiveFor(businessEntityId, nowUtc);
        if (entry == null)
            return ("off-shift", null, null);
        var window = new ShiftWindow(entry.ShiftId, entry.ShiftStart, entry.ShiftEnd);
        var onShift = nowUtc >= window.StartOn(entry.WorkDate) && nowUtc < window.EndOn(entry.WorkDate);
        return (onShift ? null : "off-shift", entry.LocationId, entry.LocationName);
    }
}

/// <summary>
/// Process-wide cache of today's published roster and approved leave, refreshed at most every
/// five minutes or immediately after an in-process roster publish / leave decision, so operator
/// assignment never issues per-assignment SQL.
/// </summary>
public static class WorkforceRosterOverlay
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static RosterOverlaySnapshot _snapshot = RosterOverlaySnapshot.Empty;
    private static DateTime _loadedAtUtc = DateTime.MinValue;

    public static void Invalidate() => _loadedAtUtc = DateTime.MinValue;

    public static async Task<RosterOverlaySnapshot> GetAsync(string connectionString, ILogger logger)
    {
        var now = DateTime.UtcNow;
        if (_snapshot.Date == now.Date && now - _loadedAtUtc < Ttl)
            return _snapshot;

        await Gate.WaitAsync();
        try
        {
            now = DateTime.UtcNow;
            if (_snapshot.Date == now.Date && now - _loadedAtUtc < Ttl)
                return _snapshot;
            try
            {
                _snapshot = await LoadAsync(connectionString, now.Date);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[Workforce] Roster overlay unavailable; using default shift behaviour.");
                _snapshot = new RosterOverlaySnapshot(now.Date, [], []);
            }
            _loadedAtUtc = now;
            return _snapshot;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<RosterOverlaySnapshot> LoadAsync(string connectionString, DateTime today)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        using var grid = await conn.QueryMultipleAsync("""
            SELECT r.BusinessEntityID, r.WorkDate, CAST(r.ShiftID AS int) AS ShiftID, s.Name AS ShiftName,
                   s.StartTime, s.EndTime, CAST(r.LocationID AS int) AS LocationID, l.Name AS LocationName
            FROM People.RosterAssignment r
            JOIN HumanResources.Shift s ON s.ShiftID = r.ShiftID
            LEFT JOIN Production.Location l ON l.LocationID = r.LocationID
            WHERE r.Status = 'Published' AND r.WorkDate IN (@today, DATEADD(day, -1, @today));
            SELECT DISTINCT BusinessEntityID FROM People.TimeOffRequest
            WHERE Status = 'Approved' AND StartDate <= @today AND EndDate >= @today;
            """, new { today });
        var entries = (await grid.ReadAsync()).Select(r => new RosterOverlayEntry(
            (int)r.BusinessEntityID, (DateTime)r.WorkDate, (int)r.ShiftID, (string?)r.ShiftName,
            (TimeSpan)r.StartTime, (TimeSpan)r.EndTime, (int?)r.LocationID, (string?)r.LocationName)).ToList();
        var onLeave = (await grid.ReadAsync<int>()).ToList();
        return new RosterOverlaySnapshot(today, entries, onLeave);
    }
}
