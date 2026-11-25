namespace Heimdall.Backend.Api.Services.Inventory;

using System;
using System.Buffers.Text;
using System.Text.Json;

/// <summary>
/// Keyset cursor of the registry: the last row's sort key and id, bound to the sort and direction it was
/// issued for. Opaque to clients (base64url JSON); a cursor of another sort is refused rather than
/// silently restarting the list.
/// </summary>
public sealed record InventoryRegistryCursor(string Sort, bool Descending, string Key, Guid Id)
{
    private sealed record Payload(string S, string D, string K, Guid I);

    /// <summary>The cursor as a URL-safe string.</summary>
    public string Encode() =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Payload(Sort, Descending ? "desc" : "asc", Key, Id)));

    /// <summary>Decodes <paramref name="value"/>; throws <see cref="InventoryRegistryQueryException"/> when it is damaged or was issued for another sort.</summary>
    public static InventoryRegistryCursor Decode(string value, string sort, bool descending)
    {
        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(Base64Url.DecodeFromChars(value.AsSpan()));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            throw new InventoryRegistryQueryException("The cursor is not valid.", ex);
        }
        if (payload is null || payload.K is null) throw new InventoryRegistryQueryException("The cursor is not valid.");
        if (!string.Equals(payload.S, sort, StringComparison.Ordinal) || !string.Equals(payload.D, descending ? "desc" : "asc", StringComparison.Ordinal))
        {
            throw new InventoryRegistryQueryException("The cursor belongs to another sort order; start again without it.");
        }
        return new InventoryRegistryCursor(sort, descending, payload.K, payload.I);
    }
}
