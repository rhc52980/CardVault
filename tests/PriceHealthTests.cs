using CardVault.Services;

namespace CardVault.Tests;

public class PriceHealthTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Prices_a_week_old_are_still_fine()
    {
        var report = PriceHealth.Judge("2026/12/24", "1.0.0", Now);

        Assert.Equal("ok", report.Status);
        Assert.Null(report.Warning);
    }

    [Fact]
    public void Older_than_a_week_is_a_warning_that_says_since_when()
    {
        var report = PriceHealth.Judge("2026/10/15", "1.0.0", Now);

        Assert.Equal("warning", report.Status);
        Assert.Equal("Prices have not updated since 15 Oct 2026", report.Warning);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_collection_with_nothing_priced_is_not_a_fault(string? date)
        => Assert.Equal("ok", PriceHealth.Judge(date, "1.0.0", Now).Status);
}
