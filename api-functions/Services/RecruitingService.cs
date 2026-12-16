using Dapper;
using Microsoft.Extensions.Logging;

namespace api_functions.Services;

public sealed record CandidateSummary(int JobCandidateId, string Name, string? CurrentTitle, decimal YearsExperience,
    IReadOnlyList<string> Skills, string? Education, string? Summary, DateTime ModifiedDate);

public sealed record CandidateDetail(int JobCandidateId, string Name, string? CurrentTitle, decimal YearsExperience,
    IReadOnlyList<string> Skills, string? Education, string? Summary, DateTime ModifiedDate,
    IReadOnlyList<CandidateEmployment> Employment);

internal sealed class JobCandidateRow
{
    public int JobCandidateID { get; set; }
    public string? Resume { get; set; }
    public DateTime ModifiedDate { get; set; }
}

/// <summary>Recruiting pipeline from HumanResources.JobCandidate (no contact details are returned).</summary>
public class RecruitingService : PeopleServiceBase
{
    public RecruitingService(string connectionString, ILogger<RecruitingService> logger)
        : base(connectionString, null, logger)
    {
    }

    public async Task<IReadOnlyList<CandidateSummary>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<JobCandidateRow>(new CommandDefinition("""
            SELECT TOP 200 JobCandidateID, CONVERT(nvarchar(max), Resume) AS Resume, ModifiedDate
            FROM HumanResources.JobCandidate ORDER BY ModifiedDate DESC, JobCandidateID DESC
            """, cancellationToken: ct));
        return rows.Select(r => ToDetail(r)).Where(d => d != null)
            .Select(d => new CandidateSummary(d!.JobCandidateId, d.Name, d.CurrentTitle, d.YearsExperience, d.Skills, d.Education,
                d.Summary, d.ModifiedDate))
            .ToList();
    }

    public async Task<CandidateDetail?> GetAsync(int jobCandidateId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<JobCandidateRow>(new CommandDefinition("""
            SELECT JobCandidateID, CONVERT(nvarchar(max), Resume) AS Resume, ModifiedDate
            FROM HumanResources.JobCandidate WHERE JobCandidateID = @jobCandidateId
            """, new { jobCandidateId }, cancellationToken: ct));
        return row == null ? null : ToDetail(row);
    }

    internal static CandidateDetail? ToDetail(JobCandidateRow row)
    {
        var parsed = ResumeParser.Parse(row.Resume, DateTime.UtcNow);
        if (parsed == null) return null;
        return new CandidateDetail(row.JobCandidateID, parsed.Name, parsed.CurrentTitle, parsed.YearsExperience, parsed.Skills,
            parsed.Education, parsed.Summary, row.ModifiedDate, parsed.Employment);
    }
}
