using System.ComponentModel.DataAnnotations;

namespace PersonalFinance.Api.DTOs;

public class TransactionQueryParameters : IValidatableObject
{
    // The NextCursor of the previous page (#146). Omit for the first page.
    // Keep the same filters while following it.
    [MaxLength(512, ErrorMessage = "Cursor is not valid")]
    public string? Cursor { get; set; }

    // Nullable, not defaulted via property initializer - [AsParameters] binds
    // non-nullable value types as required query params and ignores C#
    // property initializers, so "no pageSize given" would 400 instead of
    // defaulting. Nullable + resolved manually avoids that.
    [Range(1, 200, ErrorMessage = "PageSize must be between 1 and 200")]
    public int? PageSize { get; set; }

    // Filters by Transaction.CategoryPrimary - lets the GUI filter the list
    // by tapping a category/pie slice
    [MaxLength(64)]
    public string? Category { get; set; }

    // Search and filters (#147). All optional, all combined with AND.

    // Text in the description, ignoring case. Matched literally: % and _
    // are not wildcards.
    [StringLength(100, MinimumLength = 2, ErrorMessage = "Search must be 2-100 characters")]
    public string? Q { get; set; }

    // Inclusive calendar days (yyyy-MM-dd), in UTC like the stored dates.
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }

    public int? AccountId { get; set; }

    // Inclusive, on the size of the amount whichever way the money went:
    // 20-50 finds a $30 purchase and a $30 refund alike.
    [Range(typeof(decimal), "0", "1000000000", ErrorMessage = "MinAmount must be between 0 and 1,000,000,000")]
    public decimal? MinAmount { get; set; }

    [Range(typeof(decimal), "0", "1000000000", ErrorMessage = "MaxAmount must be between 0 and 1,000,000,000")]
    public decimal? MaxAmount { get; set; }

    public int ResolvedPageSize => PageSize ?? 50;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (From is { } from && To is { } to && from > to)
            yield return new ValidationResult("From must be on or before To", [nameof(From)]);
        if (MinAmount is { } min && MaxAmount is { } max && min > max)
            yield return new ValidationResult("MinAmount must not be more than MaxAmount", [nameof(MinAmount)]);
        if (Q is not null && string.IsNullOrWhiteSpace(Q))
            yield return new ValidationResult("Search must be 2-100 characters", [nameof(Q)]);
    }
}
