using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PersonalFinance.Api.Data;
using PersonalFinance.Api.DTOs;
using PersonalFinance.Api.Entities;
using PersonalFinance.Api.Middleware;
using PersonalFinance.Api.Services;
using PersonalFinance.Shared.DTOs;

namespace PersonalFinance.Api.Endpoints;

public static class TransactionEndpoints
{
    public static void MapTransactionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/transactions", async (
            [AsParameters] TransactionQueryParameters query,
            AppDbContext db,
            UserManager<User> userManager,
            TransactionCursor cursors,
            HttpContext http,
            ILogger<Program> logger) =>
        {
            var userId = userManager.GetUserId(http.User);
            if (userId == null) return Results.Unauthorized();

            var transactionsQuery = db.Transactions.AsQueryable();

            if (!string.IsNullOrWhiteSpace(query.Category))
            {
                transactionsQuery = transactionsQuery.Where(t => t.CategoryPrimary == query.Category);
            }

            // Keyset pagination (#146): continue strictly after the last row
            // of the previous page in (Date desc, TransactionId desc) order.
            // TransactionId breaks ties between same-day rows, so nothing is
            // skipped or repeated, and rows a sync inserts above the cursor
            // don't shift the pages below it the way OFFSET did.
            if (!string.IsNullOrEmpty(query.Cursor))
            {
                if (!cursors.TryDecode(query.Cursor, userId, out var afterDate, out var afterId))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["cursor"] = ["Cursor is not valid. Start again from the first page."]
                    });
                }

                transactionsQuery = TransactionCursor.After(transactionsQuery, afterDate, afterId);
            }

            var pageSize = query.ResolvedPageSize;

            // One extra row says whether another page exists without a COUNT.
            var transactions = await transactionsQuery
                .OrderByDescending(t => t.Date)
                .ThenByDescending(t => t.TransactionId)
                .Take(pageSize + 1)
                .Select(t => new TransactionResponse
                {
                    TransactionId = t.TransactionId,
                    Amount = t.Amount,
                    Description = t.Description,
                    Date = t.Date,
                    CategoryPrimary = t.CategoryPrimary,
                    PlaidCategoryPrimary = t.CategoryRuleId != null ? t.PlaidCategoryPrimary : null,
                    CategoryRuleId = t.CategoryRuleId
                })
                .ToListAsync();

            string? nextCursor = null;
            if (transactions.Count > pageSize)
            {
                transactions.RemoveAt(pageSize);
                var last = transactions[^1];
                nextCursor = cursors.Encode(userId, last.Date, last.TransactionId);
            }

            logger.LogInformation(
                "Returned {Count} transactions for user {UserId} (continued: {Continued}, more: {HasMore}, category {Category})",
                transactions.Count, userId, query.Cursor is not null, nextCursor is not null, query.Category ?? "(none)");

            return Results.Ok(new CursorPage<TransactionResponse>
            {
                Items = transactions,
                NextCursor = nextCursor
            });
        })
        .RequireAuthorization()
        .AddEndpointFilter<ValidationFilter<TransactionQueryParameters>>();

        // Spend by category for a given month (defaults to the current month).
        // Excludes pending transactions - they can still change amount/category
        // before they post, so including them would make totals unstable.
        app.MapGet("/transactions/summary", async (
            string? month,
            AppDbContext db,
            UserManager<User> userManager,
            SummaryCache summaryCache,
            HttpContext http,
            ILogger<Program> logger) =>
        {
            var userId = userManager.GetUserId(http.User);
            if (userId == null) return Results.Unauthorized();

            if (!TryResolveMonthPeriod(month, out var periodStart))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["month"] = ["month must be in yyyy-MM format, e.g. 2026-09"]
                });
            }

            var cacheKey = summaryCache.TransactionsSummaryKey(userId, periodStart);
            if (summaryCache.TryGet<List<TransactionSummaryResponse>>(cacheKey, out var cached))
            {
                logger.LogInformation(
                    "Returned spend summary for user {UserId}, period {PeriodStart:yyyy-MM} from cache",
                    userId, periodStart);
                return Results.Ok(cached);
            }

            var periodEnd = periodStart.AddMonths(1);

            var summary = await db.Transactions
                .Where(t => !t.IsPending && t.Date >= periodStart && t.Date < periodEnd)
                .GroupBy(t => t.CategoryPrimary ?? "Uncategorized")
                .Select(g => new TransactionSummaryResponse
                {
                    Category = g.Key,
                    Total = g.Sum(t => t.Amount),
                    TransactionCount = g.Count()
                })
                .OrderByDescending(s => s.Total)
                .ToListAsync();

            logger.LogInformation(
                "Returned spend summary for user {UserId}, period {PeriodStart:yyyy-MM}, {CategoryCount} categories",
                userId, periodStart, summary.Count);

            summaryCache.Set(cacheKey, summary);
            return Results.Ok(summary);
        }).RequireAuthorization();

        // Every category the user has transactions in, across all time - what
        // the app's category filter offers. (/transactions/summary is per
        // month, so building the filter from it hid older categories, and its
        // "Uncategorized" bucket isn't a filterable value.)
        app.MapGet("/transactions/categories", async (AppDbContext db) =>
        {
            var categories = await db.Transactions
                .Where(t => t.CategoryPrimary != null)
                .Select(t => t.CategoryPrimary!)
                .Distinct()
                .OrderBy(c => c)
                .ToListAsync();

            return Results.Ok(categories);
        }).RequireAuthorization();

        // Income vs. expense for a given month (same default/format as
        // /transactions/summary). Only transactions Spending.CountedInCashflow
        // keeps - no pending, transfers or credit card payments.
        app.MapGet("/transactions/cashflow", async (
            string? month,
            AppDbContext db,
            UserManager<User> userManager,
            SummaryCache summaryCache,
            HttpContext http,
            ILogger<Program> logger) =>
        {
            var userId = userManager.GetUserId(http.User);
            if (userId == null) return Results.Unauthorized();

            if (!TryResolveMonthPeriod(month, out var periodStart))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["month"] = ["month must be in yyyy-MM format, e.g. 2026-09"]
                });
            }

            var cacheKey = summaryCache.CashflowKey(userId, periodStart);
            if (summaryCache.TryGet<CashflowResponse>(cacheKey, out var cached))
            {
                logger.LogInformation(
                    "Returned cash flow for user {UserId}, period {PeriodStart:yyyy-MM} from cache",
                    userId, periodStart);
                return Results.Ok(cached);
            }

            var periodEnd = periodStart.AddMonths(1);

            // Plaid convention: positive Amount = money out (expense),
            // negative Amount = money in (income) - see /transactions/summary
            // for the same convention showing up in per-category totals.
            var cashflowTransactions = db.Transactions
                .CountedInCashflow()
                .Where(t => t.Date >= periodStart && t.Date < periodEnd);

            var income = await cashflowTransactions
                .Where(t => t.Amount < 0)
                .SumAsync(t => -t.Amount);

            var expenses = await cashflowTransactions
                .Where(t => t.Amount >= 0)
                .SumAsync(t => t.Amount);

            logger.LogInformation(
                "Returned cash flow for user {UserId}, period {PeriodStart:yyyy-MM}",
                userId, periodStart);

            var response = new CashflowResponse
            {
                Income = income,
                Expenses = expenses,
                Net = income - expenses
            };

            summaryCache.Set(cacheKey, response);
            return Results.Ok(response);
        }).RequireAuthorization();

        app.MapPost("/transactions/sync", async (
            PlaidSyncService syncService,
            AppDbContext db,
            UserManager<User> userManager,
            SummaryCache summaryCache,
            SyncNotifier syncNotifier,
            HttpContext http,
            ILogger<Program> logger) =>
        {
            var userId = userManager.GetUserId(http.User);
            if (userId == null) return Results.Unauthorized();

            var accounts = await db.Accounts.Where(a => a.UserId == userId).ToListAsync();
            var items = PlaidSyncService.GroupByItem(accounts).ToList();

            int totalAdded = 0, totalModified = 0, totalRemoved = 0;
            var failedAccountIds = new List<int>();

            // One broken bank connection (e.g. ITEM_LOGIN_REQUIRED, or a token
            // that no longer decrypts) mustn't stop the user's other banks
            // syncing - same as the scheduled job (#59).
            foreach (var itemAccounts in items)
            {
                try
                {
                    var (added, modified, removed) = await syncService.SyncItemAsync(itemAccounts);
                    totalAdded += added;
                    totalModified += modified;
                    totalRemoved += removed;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Manual sync failed for Plaid Item with accounts {AccountIds}",
                        itemAccounts.Select(a => a.AccountId));
                    failedAccountIds.AddRange(itemAccounts.Select(a => a.AccountId));
                }
            }

            // Balances/transactions just changed - cached summaries for this
            // user are now stale.
            summaryCache.InvalidateForUser(userId);

            // Let any connected client know without them having to poll.
            await syncNotifier.NotifySyncCompletedAsync(userId, totalAdded, totalModified, totalRemoved);

            var result = new SyncResponse(totalAdded, totalModified, totalRemoved, failedAccountIds);

            // Partial success is still success; only fail when nothing synced.
            var allFailed = items.Count > 0 && failedAccountIds.Count == accounts.Count;
            return allFailed
                ? Results.Json(result, statusCode: StatusCodes.Status502BadGateway)
                : Results.Ok(result);
        }).RequireAuthorization();

        app.MapDelete("/transactions/{id}", async (
            int id,
            AppDbContext db,
            IAuthorizationService authorizationService,
            SummaryCache summaryCache,
            HttpContext http,
            ILogger<Program> logger) =>
        {
            var transaction = await db.Transactions
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(t => t.TransactionId == id);

            if (transaction == null)
            {
                logger.LogWarning("Transaction {TransactionId} not found for delete request", id);
                return Results.NotFound();
            }

            var auth = await authorizationService.AuthorizeAsync(
                http.User, transaction, "ResourceOwner");

            if (!auth.Succeeded)
            {
                logger.LogWarning(
                    "User {UserId} forbidden from deleting transaction {TransactionId}",
                    http.User.Identity?.Name, id);
                return Results.Forbid();
            }

            db.Transactions.Remove(transaction);
            await db.SaveChangesAsync();

            // The owner's cached summaries/cashflow still count it otherwise.
            summaryCache.InvalidateForUser(transaction.UserId);

            logger.LogInformation("Transaction {TransactionId} deleted", id);

            return Results.NoContent();
        }).RequireAuthorization();
    }

    // Shared by /transactions/summary and /transactions/cashflow - resolves
    // a "yyyy-MM" query param to the first instant of that month (UTC),
    // defaulting to the current month when omitted. Returns false (instead
    // of throwing) on an unparseable month so callers can turn it into a
    // 400 ValidationProblem.
    private static bool TryResolveMonthPeriod(string? month, out DateTime periodStart)
    {
        if (string.IsNullOrWhiteSpace(month))
        {
            var now = DateTime.UtcNow;
            periodStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            return true;
        }

        if (DateTime.TryParseExact(
            month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            periodStart = DateTime.SpecifyKind(new DateTime(parsed.Year, parsed.Month, 1), DateTimeKind.Utc);
            return true;
        }

        periodStart = default;
        return false;
    }
}

public record SyncResponse(int Added, int Modified, int Removed, List<int> FailedAccountIds);
