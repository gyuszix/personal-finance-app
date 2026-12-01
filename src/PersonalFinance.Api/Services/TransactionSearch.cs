using Microsoft.EntityFrameworkCore;
using PersonalFinance.Api.DTOs;
using PersonalFinance.Api.Entities;

namespace PersonalFinance.Api.Services;

// The /transactions filters (#147). Every one narrows the per-user rows the
// query filter (and RLS) already scoped, so a filter naming someone else's
// account just matches nothing.
public static class TransactionSearch
{
    public static IQueryable<Transaction> Apply(IQueryable<Transaction> query, TransactionQueryParameters p)
    {
        if (!string.IsNullOrWhiteSpace(p.Category))
            query = query.Where(t => t.CategoryPrimary == p.Category);

        if (!string.IsNullOrWhiteSpace(p.Q))
        {
            var pattern = "%" + EscapeLike(p.Q.Trim()) + "%";
            query = query.Where(t => EF.Functions.ILike(t.Description, pattern, @"\"));
        }

        if (p.From is { } from)
        {
            var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(t => t.Date >= start);
        }

        if (p.To is { } to)
        {
            // Half-open, so the whole of the To day is included.
            var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(t => t.Date < end);
        }

        if (p.AccountId is { } accountId)
            query = query.Where(t => t.AccountId == accountId);

        // On the size of the amount. Written as two ranges rather than
        // Math.Abs(Amount) so each side stays a plain comparison.
        if (p.MinAmount is { } min)
            query = query.Where(t => t.Amount >= min || t.Amount <= -min);
        if (p.MaxAmount is { } max)
            query = query.Where(t => t.Amount <= max && t.Amount >= -max);

        return query;
    }

    // ILIKE treats % and _ as wildcards and \ as the escape. A search for
    // "50%" should find "50% off", not everything starting with "50".
    public static string EscapeLike(string text) =>
        text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}
