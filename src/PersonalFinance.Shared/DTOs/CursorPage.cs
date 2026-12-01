namespace PersonalFinance.Shared.DTOs;

// One page of a keyset-paginated list (#146). Pass NextCursor back as
// ?cursor= to get the page after this one; null means this is the last page.
// There's no total count on purpose: counting is a scan of every matching
// row, which is the cost keyset pagination exists to avoid.
public class CursorPage<T>
{
    public List<T> Items { get; set; } = [];
    public string? NextCursor { get; set; }
    public bool HasMore => NextCursor is not null;
}
