using System.Net;
using System.Net.Http.Json;
using PersonalFinance.Shared.DTOs;

namespace PersonalFinance.Tests;

public class TransactionEndpointsTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    [Fact]
    public async Task Delete_InvalidatesCachedSummary()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 10m);
        var doomed = await user.AddTransactionAsync(account, 25m);

        // Prime the cache.
        var before = await user.Client.GetFromJsonAsync<List<TransactionSummaryResponse>>("/api/v1/transactions/summary");
        Assert.Equal(35m, before!.Single().Total);

        var delete = await user.Client.DeleteAsync($"/api/v1/transactions/{doomed.TransactionId}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var after = await user.Client.GetFromJsonAsync<List<TransactionSummaryResponse>>("/api/v1/transactions/summary");
        Assert.Equal(10m, after!.Single().Total);
    }

    [Fact]
    public async Task List_PagesNewestFirst_WithACursor()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 5; i++)
            await user.AddTransactionAsync(account, i + 1, date: now.AddDays(-i));

        var page1 = await PageAsync(user, "pageSize=2");
        var page2 = await PageAsync(user, $"pageSize=2&cursor={page1.NextCursor}");
        var page3 = await PageAsync(user, $"pageSize=2&cursor={page2.NextCursor}");

        Assert.Equal([1m, 2m], page1.Items.Select(t => t.Amount));
        Assert.True(page1.HasMore);
        Assert.Equal([3m, 4m], page2.Items.Select(t => t.Amount));
        Assert.Equal([5m], page3.Items.Select(t => t.Amount));
        Assert.False(page3.HasMore);
        Assert.Null(page3.NextCursor);
    }

    [Fact]
    public async Task List_ExactlyFullLastPage_HasNoNextCursor()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 1m);
        await user.AddTransactionAsync(account, 2m);

        var page = await PageAsync(user, "pageSize=2");

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task List_SameDateRows_AreNeitherSkippedNorRepeated()
    {
        // Plaid dates are days, so ties on Date are the normal case. The
        // cursor has to break them on TransactionId.
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var day = DateTime.UtcNow.Date;
        var ids = new List<int>();
        for (var i = 0; i < 7; i++)
            ids.Add((await user.AddTransactionAsync(account, i + 1, date: day)).TransactionId);

        var seen = new List<int>();
        string? cursor = null;
        do
        {
            var page = await PageAsync(user, cursor is null ? "pageSize=3" : $"pageSize=3&cursor={cursor}");
            seen.AddRange(page.Items.Select(t => t.TransactionId));
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(ids.OrderDescending(), seen);
    }

    [Fact]
    public async Task List_RowsAddedAboveTheCursor_DontShiftLaterPages()
    {
        // With OFFSET, a sync landing between page 1 and page 2 pushed a row
        // from page 1 onto page 2, and the user saw it twice.
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 4; i++)
            await user.AddTransactionAsync(account, i + 1, date: now.AddDays(-i - 1));

        var page1 = await PageAsync(user, "pageSize=2");
        await user.AddTransactionAsync(account, 99m, date: now);
        var page2 = await PageAsync(user, $"pageSize=2&cursor={page1.NextCursor}");

        Assert.Equal([3m, 4m], page2.Items.Select(t => t.Amount));
    }

    [Theory]
    [InlineData("not-a-cursor")]
    [InlineData("AAAA")]
    public async Task List_RejectsAMalformedCursor(string cursor)
    {
        var user = await TestUser.CreateAsync(factory);

        var response = await user.Client.GetAsync($"/api/v1/transactions?cursor={cursor}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task List_RejectsATamperedCursor()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 1m);
        await user.AddTransactionAsync(account, 2m);
        var cursor = (await PageAsync(user, "pageSize=1")).NextCursor!;

        var flipped = (cursor[^2] == 'A' ? 'B' : 'A');
        var tampered = cursor[..^2] + flipped + cursor[^1];
        var response = await user.Client.GetAsync($"/api/v1/transactions?cursor={tampered}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task List_RejectsAnotherUsersCursor()
    {
        var owner = await TestUser.CreateAsync(factory);
        var other = await TestUser.CreateAsync(factory);
        var account = await owner.AddAccountAsync();
        await owner.AddTransactionAsync(account, 1m);
        await owner.AddTransactionAsync(account, 2m);
        var cursor = (await PageAsync(owner, "pageSize=1")).NextCursor!;

        var response = await other.Client.GetAsync($"/api/v1/transactions?cursor={cursor}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task List_CursorWorksTogetherWithTheCategoryFilter()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 4; i++)
            await user.AddTransactionAsync(account, i + 1, category: i % 2 == 0 ? "TRAVEL" : "FOOD_AND_DRINK", date: now.AddDays(-i));

        var page1 = await PageAsync(user, "pageSize=1&category=TRAVEL");
        var page2 = await PageAsync(user, $"pageSize=1&category=TRAVEL&cursor={page1.NextCursor}");

        Assert.Equal([1m], page1.Items.Select(t => t.Amount));
        Assert.Equal([3m], page2.Items.Select(t => t.Amount));
        Assert.False(page2.HasMore);
    }

    private static async Task<CursorPage<TransactionResponse>> PageAsync(TestUser user, string query) =>
        (await user.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>($"/api/v1/transactions?{query}"))!;

    [Fact]
    public async Task List_FiltersByCategory()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 10m, category: "FOOD_AND_DRINK");
        await user.AddTransactionAsync(account, 20m, category: "TRAVEL");

        var result = await user.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>("/api/v1/transactions?category=TRAVEL");

        Assert.Equal([20m], result!.Items.Select(t => t.Amount));
    }

    [Theory]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=201")]
    public async Task List_RejectsOutOfRangePaging(string query)
    {
        var user = await TestUser.CreateAsync(factory);

        var response = await user.Client.GetAsync($"/api/v1/transactions?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Summary_GroupsByCategory_ExcludingPendingAndOtherMonths()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, 10m, category: "FOOD_AND_DRINK");
        await user.AddTransactionAsync(account, 5m, category: "FOOD_AND_DRINK");
        await user.AddTransactionAsync(account, 40m, category: null);
        await user.AddTransactionAsync(account, 99m, category: "FOOD_AND_DRINK", pending: true);
        await user.AddTransactionAsync(account, 77m, category: "FOOD_AND_DRINK", date: DateTime.UtcNow.AddMonths(-2));

        var summary = await user.Client.GetFromJsonAsync<List<TransactionSummaryResponse>>("/api/v1/transactions/summary");

        Assert.Collection(summary!,
            s => { Assert.Equal("Uncategorized", s.Category); Assert.Equal(40m, s.Total); },
            s => { Assert.Equal("FOOD_AND_DRINK", s.Category); Assert.Equal(15m, s.Total); Assert.Equal(2, s.TransactionCount); });
    }

    [Fact]
    public async Task Summary_ForAGivenMonth_OnlyCountsThatMonth()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        var march = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc);
        await user.AddTransactionAsync(account, 12m, date: march);
        await user.AddTransactionAsync(account, 30m);

        var summary = await user.Client.GetFromJsonAsync<List<TransactionSummaryResponse>>("/api/v1/transactions/summary?month=2026-03");

        Assert.Equal(12m, summary!.Single().Total);
    }

    [Theory]
    [InlineData("/api/v1/transactions/summary?month=2026-13")]
    [InlineData("/api/v1/transactions/summary?month=March")]
    [InlineData("/api/v1/transactions/cashflow?month=2026/03")]
    public async Task MonthEndpoints_RejectMalformedMonth(string url)
    {
        var user = await TestUser.CreateAsync(factory);

        var response = await user.Client.GetAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Cashflow_SplitsIncomeAndExpenses_IgnoringTransfers()
    {
        var user = await TestUser.CreateAsync(factory);
        var account = await user.AddAccountAsync();
        await user.AddTransactionAsync(account, -1000m, category: "INCOME");   // Plaid: negative = money in
        await user.AddTransactionAsync(account, 300m, category: "RENT_AND_UTILITIES");
        await user.AddTransactionAsync(account, 500m, category: "TRANSFER_OUT");
        await user.AddTransactionAsync(account, -500m, category: "TRANSFER_IN");

        var cashflow = await user.Client.GetFromJsonAsync<CashflowResponse>("/api/v1/transactions/cashflow");

        Assert.Equal(1000m, cashflow!.Income);
        Assert.Equal(300m, cashflow.Expenses);
        Assert.Equal(700m, cashflow.Net);
    }

    // The purchase on the card is the spending; paying the card from checking
    // is not spending again, and the payment landing on the card isn't income.
    [Fact]
    public async Task Cashflow_IgnoresCreditCardPayments_OnBothSides()
    {
        var user = await TestUser.CreateAsync(factory);
        var checking = await user.AddAccountAsync();
        var card = await user.AddAccountAsync(accountType: "Credit");
        await user.AddTransactionAsync(card, 200m, category: "FOOD_AND_DRINK");
        await user.AddTransactionAsync(checking, 200m, category: "LOAN_PAYMENTS",
            detailedCategory: "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT");
        await user.AddTransactionAsync(card, -200m, category: "LOAN_PAYMENTS",
            detailedCategory: "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT");
        await user.AddTransactionAsync(checking, 150m, category: "LOAN_PAYMENTS",
            detailedCategory: "LOAN_PAYMENTS_CAR_PAYMENT");

        var cashflow = await user.Client.GetFromJsonAsync<CashflowResponse>("/api/v1/transactions/cashflow");

        Assert.Equal(0m, cashflow!.Income);
        Assert.Equal(350m, cashflow.Expenses);
    }

    [Fact]
    // Row-level security hides other users' rows entirely, so it's a 404 -
    // the same as accounts, and no hint that the id exists (#119).
    public async Task Delete_SomeoneElsesTransaction_IsNotFoundAndKeepsIt()
    {
        var owner = await TestUser.CreateAsync(factory);
        var intruder = await TestUser.CreateAsync(factory);
        var transaction = await owner.AddTransactionAsync(await owner.AddAccountAsync(), 10m);

        var response = await intruder.Client.DeleteAsync($"/api/v1/transactions/{transaction.TransactionId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var stillThere = await owner.Client.GetFromJsonAsync<CursorPage<TransactionResponse>>("/api/v1/transactions");
        Assert.Single(stillThere!.Items);
    }

    [Fact]
    public async Task Delete_MissingTransaction_IsNotFound()
    {
        var user = await TestUser.CreateAsync(factory);

        var response = await user.Client.DeleteAsync("/api/v1/transactions/999999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Endpoints_RequireAuthentication()
    {
        var anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/transactions")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/accounts/summary")).StatusCode);
    }
}
