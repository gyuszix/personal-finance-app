using System.Globalization;
using PersonalFinance.Shared;

namespace PersonalFinance.Tests;

// The app-side filter model behind the Transactions filter bar (#147).
public class TransactionFilterTests
{
    [Fact]
    public void None_IsEmpty_AndAnyFieldMakesItNotEmpty()
    {
        Assert.True(TransactionFilter.None.IsEmpty);
        Assert.True(new TransactionFilter().IsEmpty);
        Assert.False((TransactionFilter.None with { AccountId = 3 }).IsEmpty);
    }

    [Theory]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("12.50", true, "12.50")]
    [InlineData("$12.50", true, "12.50")]
    [InlineData("1,234.5", true, "1234.5")]
    [InlineData("twelve", false, null)]
    public void TryParseAmount_EnUs(string text, bool ok, string? expected)
    {
        Assert.Equal(ok, TransactionFilter.TryParseAmount(text, CultureInfo.GetCultureInfo("en-US"), out var amount));
        Assert.Equal(expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture), amount);
    }

    [Fact]
    public void TryParseAmount_UsesTheUsersLocale_AndQueryIsInvariant()
    {
        Assert.True(TransactionFilter.TryParseAmount("12,50", CultureInfo.GetCultureInfo("de-DE"), out var amount));

        var filter = TransactionFilter.None with { MinAmount = amount };

        Assert.Equal("12.50", filter.MinAmountQuery);
    }

    [Fact]
    public void DateQueries_AreIsoDays()
    {
        var filter = TransactionFilter.None with { From = new DateOnly(2026, 3, 4), To = new DateOnly(2026, 3, 31) };

        Assert.Equal("2026-03-04", filter.FromQuery);
        Assert.Equal("2026-03-31", filter.ToQuery);
    }

    [Theory]
    [InlineData(null, null, null, null, null, true)]
    [InlineData("a", null, null, null, null, false)]
    [InlineData("ab", null, null, null, null, true)]
    [InlineData(null, "2026-03-02", "2026-03-01", null, null, false)]
    [InlineData(null, "2026-03-01", "2026-03-01", null, null, true)]
    [InlineData(null, null, null, "50", "20", false)]
    [InlineData(null, null, null, "-1", null, false)]
    [InlineData(null, null, null, "20", "20", true)]
    public void Validate_MatchesTheApiLimits(string? search, string? from, string? to, string? min, string? max, bool valid)
    {
        var filter = new TransactionFilter
        {
            Search = search,
            From = from is null ? null : DateOnly.Parse(from, CultureInfo.InvariantCulture),
            To = to is null ? null : DateOnly.Parse(to, CultureInfo.InvariantCulture),
            MinAmount = min is null ? null : decimal.Parse(min, CultureInfo.InvariantCulture),
            MaxAmount = max is null ? null : decimal.Parse(max, CultureInfo.InvariantCulture)
        };

        Assert.Equal(valid, filter.Validate() is null);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("  uber eats ", "uber eats")]
    public void NormaliseSearch_TrimsAndBlankIsNone(string? text, string? expected) =>
        Assert.Equal(expected, TransactionFilter.NormaliseSearch(text));
}
