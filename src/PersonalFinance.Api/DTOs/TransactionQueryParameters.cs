using System.ComponentModel.DataAnnotations;

namespace PersonalFinance.Api.DTOs;

public class TransactionQueryParameters
{
    // The NextCursor of the previous page (#146). Omit for the first page.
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
    public string? Category { get; set; }

    public int ResolvedPageSize => PageSize ?? 50;
}
