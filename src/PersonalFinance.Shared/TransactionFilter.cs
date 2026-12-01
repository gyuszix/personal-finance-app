using System.Globalization;

namespace PersonalFinance.Shared;

// What the Transactions screen is filtered by (#147), and how that becomes
// GET /transactions query values. Lives here rather than in the app so the
// parsing and validation can be unit tested without MAUI.
public sealed record TransactionFilter
{
    public string? Category { get; init; }
    public string? Search { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public int? AccountId { get; init; }
    public decimal? MinAmount { get; init; }
    public decimal? MaxAmount { get; init; }

    public static TransactionFilter None { get; } = new();

    public bool IsEmpty => this == None;

    // The same limits the API enforces, checked before sending so the user
    // sees which field is wrong instead of a failed load.
    public string? Validate()
    {
        if (Search is { Length: > 0 and < 2 }) return "Search needs at least 2 characters.";
        if (Search is { Length: > 100 }) return "Search can be at most 100 characters.";
        if (From > To) return "The start date is after the end date.";
        if (MinAmount < 0 || MaxAmount < 0) return "Amounts can't be negative.";
        if (MinAmount > MaxAmount) return "The minimum amount is more than the maximum.";
        return null;
    }

    // Query values, formatted culture-invariantly: the API expects
    // yyyy-MM-dd and a '.' decimal separator whatever the device locale.
    public string? FromQuery => From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string? ToQuery => To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string? MinAmountQuery => MinAmount?.ToString(CultureInfo.InvariantCulture);
    public string? MaxAmountQuery => MaxAmount?.ToString(CultureInfo.InvariantCulture);

    // Search text as typed: trimmed, and blank means no search.
    public static string? NormaliseSearch(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // An amount box: blank is "no limit", otherwise a number in the user's
    // own locale ("12,50" in de-DE), currency symbol allowed.
    public static bool TryParseAmount(string? text, CultureInfo culture, out decimal? amount)
    {
        amount = null;
        if (string.IsNullOrWhiteSpace(text)) return true;

        var cleaned = text.Trim().Replace(culture.NumberFormat.CurrencySymbol, "").Trim();
        if (!decimal.TryParse(cleaned, NumberStyles.Number, culture, out var value)) return false;

        amount = value;
        return true;
    }
}
