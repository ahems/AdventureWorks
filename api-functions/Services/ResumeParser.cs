using System.Globalization;
using System.Xml.Linq;

namespace api_functions.Services;

public sealed record CandidateEmployment(string? Employer, string? Title, string? StartDate, string? EndDate, string? Summary);

public sealed record ParsedResume(
    string Name,
    string? CurrentTitle,
    decimal YearsExperience,
    IReadOnlyList<string> Skills,
    string? Education,
    string? Summary,
    IReadOnlyList<CandidateEmployment> Employment);

/// <summary>
/// Parses AdventureWorks <c>HumanResources.JobCandidate.Resume</c> XML. Contact details
/// (address, telephone, e-mail, web site) are deliberately never read.
/// </summary>
public static class ResumeParser
{
    public static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/adventure-works/Resume";
    public const int MaxSummaryLength = 400;

    public static ParsedResume? Parse(string? xml, DateTime? asOf = null)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        XElement root;
        try
        {
            root = XElement.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        var nameEl = root.Element(Ns + "Name");
        var name = string.Join(' ', new[] { "Name.First", "Name.Middle", "Name.Last" }
            .Select(n => Text(nameEl?.Element(Ns + n))).Where(s => !string.IsNullOrEmpty(s)));

        var now = (asOf ?? DateTime.UtcNow).Date;
        var jobs = root.Elements(Ns + "Employment")
            .Select(e => new
            {
                Start = Date(e.Element(Ns + "Emp.StartDate")),
                End = Date(e.Element(Ns + "Emp.EndDate")),
                Employment = new CandidateEmployment(
                    Text(e.Element(Ns + "Emp.OrgName")),
                    Text(e.Element(Ns + "Emp.JobTitle")),
                    Date(e.Element(Ns + "Emp.StartDate"))?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Date(e.Element(Ns + "Emp.EndDate"))?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Truncate(Collapse(Text(e.Element(Ns + "Emp.Responsibility"))))),
                Categories = new[] { Text(e.Element(Ns + "Emp.FunctionCategory")), Text(e.Element(Ns + "Emp.IndustryCategory")) },
            })
            .OrderByDescending(j => j.Start ?? DateTime.MinValue)
            .ToList();

        var days = jobs.Where(j => j.Start != null)
            .Sum(j => Math.Max(0, ((j.End ?? now) - j.Start!.Value).TotalDays));

        var education = root.Elements(Ns + "Education").FirstOrDefault();
        var degree = Text(education?.Element(Ns + "Edu.Degree"));
        var major = Text(education?.Element(Ns + "Edu.Major"));
        var educationText = string.Join(", ", new[] { degree, major }.Where(s => !string.IsNullOrEmpty(s)));

        var skills = jobs.SelectMany(j => j.Categories)
            .Append(major)
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var skillsText = Collapse(Text(root.Element(Ns + "Skills")));
        return new ParsedResume(
            string.IsNullOrEmpty(name) ? "Unnamed candidate" : name,
            jobs.FirstOrDefault()?.Employment.Title,
            Math.Round((decimal)(days / 365.25), 1),
            skills,
            educationText.Length == 0 ? null : educationText,
            Truncate(skillsText),
            jobs.Select(j => j.Employment).ToList());
    }

    private static string? Text(XElement? element)
    {
        var value = element?.Value.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static DateTime? Date(XElement? element)
    {
        var value = Text(element)?.TrimEnd('Z', 'z');
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Date : null;
    }

    private static string? Collapse(string? value) =>
        value == null ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? Truncate(string? value) =>
        value is { Length: > MaxSummaryLength } ? value[..(MaxSummaryLength - 1)].TrimEnd() + "…" : value;
}
