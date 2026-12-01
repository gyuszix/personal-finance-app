using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using PersonalFinance.Api.Entities;

namespace PersonalFinance.Api.Services;

// The position after the last row of a /transactions page (#146): the
// (Date, TransactionId) of that row, which is the list's sort key, plus the
// user it was issued to.
//
// Opaque and authenticated (Data Protection), so clients can't build or edit
// one and the format can change without breaking anyone. Binding it to the
// user means a cursor copied from another account is rejected rather than
// just resolving to a position in your own data; the query filter and RLS
// would keep the rows isolated either way.
public sealed class TransactionCursor(IDataProtectionProvider provider)
{
    // Changing the payload layout? Bump the purpose so old cursors fail
    // cleanly (400) instead of being misread.
    private readonly IDataProtector _protector = provider.CreateProtector("PersonalFinance.TransactionCursor.v1");

    public string Encode(string userId, DateTime date, int transactionId)
    {
        var user = System.Text.Encoding.UTF8.GetBytes(userId);
        var payload = new byte[12 + user.Length];
        BinaryPrimitives.WriteInt64BigEndian(payload, date.ToUniversalTime().Ticks);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(8), transactionId);
        user.CopyTo(payload, 12);
        return WebEncoders.Base64UrlEncode(_protector.Protect(payload));
    }

    public bool TryDecode(string cursor, string userId, out DateTime date, out int transactionId)
    {
        date = default;
        transactionId = default;

        byte[] payload;
        try
        {
            payload = _protector.Unprotect(WebEncoders.Base64UrlDecode(cursor));
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }

        if (payload.Length < 12) return false;
        if (!System.Text.Encoding.UTF8.GetString(payload, 12, payload.Length - 12).Equals(userId, StringComparison.Ordinal))
            return false;

        var ticks = BinaryPrimitives.ReadInt64BigEndian(payload);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return false;

        date = new DateTime(ticks, DateTimeKind.Utc);
        transactionId = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(8));
        return true;
    }

    // Rows strictly after (date, transactionId) in the list's
    // (Date desc, TransactionId desc) order. Written as a row-value
    // comparison, (Date, TransactionId) < (@date, @id), so Postgres seeks to
    // the position in IX_Transactions_UserId_Date_TransactionId; the
    // equivalent OR form only bounds the scan on Date.
    public static IQueryable<Transaction> After(IQueryable<Transaction> query, DateTime date, int transactionId) =>
        query.Where(t => EF.Functions.LessThan(
            ValueTuple.Create(t.Date, t.TransactionId),
            ValueTuple.Create(date, transactionId)));
}
