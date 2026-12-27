namespace DesktopNMS.Core.Services.Advisories;

/// <summary>
/// Orders two firmware versions, for releases that NVD's dictionary doesn't list. Vendors use letters for
/// trains and rebuilds that have no general order, so it answers only when the numbers settle it.
/// </summary>
internal static class FirmwareVersion
{
    /// <returns>Below, equal to or above zero, or null when the order isn't known.</returns>
    internal static int? Compare(string left, string right)
    {
        var a = Tokens(left);
        var b = Tokens(right);
        for (var index = 0; index < Math.Max(a.Count, b.Count); index++)
        {
            // 17.3 and 17.3.0 are the same release.
            var x = index < a.Count ? a[index] : "0";
            var y = index < b.Count ? b[index] : "0";
            var order = string.CompareOrdinal(x, y);
            if (order == 0)
            {
                continue;
            }

            if (!char.IsAsciiDigit(x[0]) || !char.IsAsciiDigit(y[0]))
            {
                return null;
            }

            return x.Length != y.Length ? x.Length.CompareTo(y.Length) : Math.Sign(order);
        }

        return 0;
    }

    /// <summary>Splits into runs of digits, without leading zeros so that length orders them, and runs of letters.</summary>
    private static List<string> Tokens(string version)
    {
        var text = version.ToLowerInvariant().AsSpan();
        if (text.Length > 1 && text[0] == 'v' && char.IsAsciiDigit(text[1]))
        {
            text = text[1..];
        }

        var tokens = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var digits = char.IsAsciiDigit(text[start]);
            var end = start;
            while (end < text.Length && char.IsAsciiDigit(text[end]) == digits && (digits || char.IsLetter(text[end])))
            {
                end++;
            }

            if (end == start)
            {
                start++;
                continue;
            }

            var token = text[start..end];
            if (digits)
            {
                token = token.TrimStart('0');
            }

            tokens.Add(token.IsEmpty ? "0" : token.ToString());
            start = end;
        }

        return tokens;
    }
}
