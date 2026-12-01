using System.Net;
using System.Net.Http.Json;
using PersonalFinance.Shared.DTOs;

namespace PersonalFinance.Tests;

// GET /transactions search and filters (#147).
public class TransactionSearchTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static async Task<List<decimal>> AmountsAsync(TestUser user, string query) =>
        (await user.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>($"/api/v1/transactions?{query}"))!
            .Items.Select(t => t.Amount).ToList();

    [Fact]
    public async Task Q_MatchesTheDescription_IgnoringCase()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 1m, description: "STARBUCKS #123");
        await user.AddTransactionAsync(account, 2m, description: "Uber Eats");

        Assert.Equal([1m], await AmountsAsync(user, "q=starbucks"));
    }

    [Theory]
    [InlineData("50%", 1)]
    [InlineData("a_b", 3)]
    public async Task Q_TreatsLikeWildcardsLiterally(string q, decimal expected)
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 1m, description: "50% off sale");
        await user.AddTransactionAsync(account, 2m, description: "5000 points");
        await user.AddTransactionAsync(account, 3m, description: "shop a_b");
        await user.AddTransactionAsync(account, 4m, description: "shop axb");

        Assert.Equal([expected], await AmountsAsync(user, $"q={Uri.EscapeDataString(q)}"));
    }

    [Fact]
    public async Task FromAndTo_AreInclusiveDays()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 1m, date: new DateTime(2026, 10, 31, 23, 0, 0, DateTimeKind.Utc));
        await user.AddTransactionAsync(account, 2m, date: new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        await user.AddTransactionAsync(account, 3m, date: new DateTime(2026, 11, 30, 23, 59, 0, DateTimeKind.Utc));
        await user.AddTransactionAsync(account, 4m, date: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal([3m, 2m], await AmountsAsync(user, "from=2026-11-01&to=2026-11-30"));
    }

    [Fact]
    public async Task AccountId_NarrowsToThatAccount()
    {
        var user = await TestUser.CreateAsync(factory);
        var checking = await user.AddAccountAsync();
        var card = await user.AddAccountAsync();
        await user.AddTransactionAsync(checking, 1m);
        await user.AddTransactionAsync(card, 2m);

        Assert.Equal([2m], await AmountsAsync(user, $"accountId={card.AccountId}"));
    }

    [Fact]
    public async Task AccountId_OfSomeoneElsesAccount_MatchesNothing()
    {
        var owner = await TestUser.CreateAsync(factory);
        var other = await TestUser.CreateAsync(factory);
        var account = await owner.AddAccountAsync();
        await owner.AddTransactionAsync(account, 1m);

        Assert.Empty(await AmountsAsync(other, $"accountId={account.AccountId}"));
    }

    [Fact]
    public async Task AmountRange_IsOnTheSize_EitherDirection()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var now = DateTime.UtcNow;
        await user.AddTransactionAsync(account, 10m, date: now.AddDays(-1));
        await user.AddTransactionAsync(account, 30m, date: now.AddDays(-2));
        await user.AddTransactionAsync(account, -30m, date: now.AddDays(-3)); // a refund
        await user.AddTransactionAsync(account, 50.01m, date: now.AddDays(-4));

        Assert.Equal([30m, -30m], await AmountsAsync(user, "minAmount=20&maxAmount=50"));
    }

    [Fact]
    public async Task Filters_Combine_AndFollowTheCursor()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 5; i++)
            await user.AddTransactionAsync(account, 10m + i, description: i % 2 == 0 ? "Coffee" : "Rent", date: now.AddDays(-i));

        var page1 = (await user.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>("/api/v1/transactions?q=coffee&minAmount=11&pageSize=1"))!;
        var page2 = (await user.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>($"/api/v1/transactions?q=coffee&minAmount=11&pageSize=1&cursor={page1.NextCursor}"))!;

        Assert.Equal([12m], page1.Items.Select(t => t.Amount));
        Assert.Equal([14m], page2.Items.Select(t => t.Amount));
        Assert.False(page2.HasMore);
    }

    [Theory]
    [InlineData("q=a")]
    [InlineData("q=%20%20%20")]
    [InlineData("from=2026-11-02&to=2026-11-01")]
    [InlineData("minAmount=50&maxAmount=20")]
    [InlineData("minAmount=-1")]
    [InlineData("from=not-a-date")]
    public async Task InvalidFilters_Are400(string query)
    {
        var user = await TestUser.CreateAsync(factory);

        var response = await user.Client.GetAsync($"/api/v1/transactions?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task FractionalAmounts_AreKept()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 30.49m);
        await user.AddTransactionAsync(account, 30.51m);

        Assert.Equal([30.51m], await AmountsAsync(user, "minAmount=30.50"));
    }
}
