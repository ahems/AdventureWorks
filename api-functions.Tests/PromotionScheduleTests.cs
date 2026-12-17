using api_functions.Services;
using Xunit;

namespace ApiFunctions.Tests;

public class PromotionScheduleTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);

    [Theory]
    // Observed live: model wrote the current year for a campaign ending after New Year.
    [InlineData("2026-12-12", "2026-01-05", "2026-12-12", "2027-01-05", true)]
    [InlineData("2026-12-14", "2027-01-04", "2026-12-14", "2027-01-04", false)]
    [InlineData("2025-12-20", "2026-01-10", "2026-12-20", "2027-01-10", true)]
    [InlineData("not-a-date", "", "2026-12-12", "2026-12-26", true)]
    [InlineData("2026-12-12", "2026-12-12", "2026-12-12", "2026-12-26", true)]
    [InlineData("2026-12-12", "2027-09-01", "2026-12-12", "2026-12-26", true)]
    [InlineData("2027-06-01", "2027-06-20", "2026-12-12", "2026-12-26", true)]
    public void Normalize_keeps_campaign_dates_valid_and_explains_corrections(
        string start, string end, string expectedStart, string expectedEnd, bool corrected)
    {
        var result = PromotionSchedule.Normalize(start, end, Today);

        Assert.Equal(DateOnly.Parse(expectedStart), result.Start);
        Assert.Equal(DateOnly.Parse(expectedEnd), result.End);
        Assert.True(result.End > result.Start);
        Assert.Equal(corrected, result.Correction != null);
    }
}
