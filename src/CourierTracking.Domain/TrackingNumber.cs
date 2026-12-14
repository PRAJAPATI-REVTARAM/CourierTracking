namespace CourierTracking.Domain;

/// <summary>
/// Rules for the customer-facing tracking identifier.
/// Customers often paste numbers with spaces, hyphens or lower-case letters
/// (for example "crx-2026-000001"); normalisation removes that noise before validation
/// so that lookups always hit the unique <c>TrackingNumber</c> index with an exact match.
/// </summary>
public static class TrackingNumber
{
    public const int MinLength = 8;
    public const int MaxLength = 32;

    /// <summary>Upper bound on raw input accepted for normalisation, to avoid processing arbitrarily large strings.</summary>
    public const int MaxRawInputLength = 64;

    /// <summary>
    /// Normalises a raw tracking number: trims, removes whitespace and hyphens, and upper-cases ASCII letters.
    /// Returns <c>false</c> when the result is not 8–32 ASCII letters/digits.
    /// </summary>
    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxRawInputLength) return false;

        Span<char> buffer = stackalloc char[MaxRawInputLength];
        var length = 0;
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c) || c == '-') continue;
            if (!char.IsAsciiLetterOrDigit(c)) return false;
            buffer[length++] = char.ToUpperInvariant(c);
        }

        if (length is < MinLength or > MaxLength) return false;
        normalized = new string(buffer[..length]);
        return true;
    }
}
