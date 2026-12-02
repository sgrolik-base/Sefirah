using Sefirah.Data.Models;

namespace Sefirah.Utils;

/// <summary>A tel: or sms: link opened from Windows.</summary>
public sealed record ExternalLink(bool IsSms, IReadOnlyList<string> Numbers, string? Body)
{
    /// <summary>Set when the call came from a validated sefirah:dial DialRequest v1.</summary>
    public DialRequestV1? DialRequest { get; init; }
}

public static class ExternalLinkParser
{
    public static bool IsMirroringUri(Uri uri) => uri.Scheme.Equals("sefirah", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(uri.Host);

    public static ExternalLink? Parse(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        var colon = rawUri.IndexOf(':');
        if (colon <= 0) return null;
        var scheme = rawUri[..colon].Trim();
        var rest = rawUri[(colon + 1)..];
        var isTel = scheme.Equals("tel", StringComparison.OrdinalIgnoreCase);
        var isSms = scheme.Equals("sms", StringComparison.OrdinalIgnoreCase) || scheme.Equals("smsto", StringComparison.OrdinalIgnoreCase);
        if (!isTel && !isSms) return null;
        if (isTel)
        {
            if (rest.IndexOfAny(['?', '#', ';', ',']) >= 0 || !TryNumber(rest, out var number)) return null;
            return new ExternalLink(false, [number], null);
        }

        var queryStart = rest.IndexOf('?');
        var addressPart = queryStart >= 0 ? rest[..queryStart] : rest;
        var query = queryStart >= 0 ? rest[(queryStart + 1)..] : string.Empty;
        var numbers = new List<string>();
        if (addressPart.Length > 0)
        {
            foreach (var address in addressPart.Split(','))
            {
                if (!TryNumber(address, out var number)) return null;
                if (!numbers.Contains(number)) numbers.Add(number);
            }
        }
        string? body = null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq >= 0 ? pair[..eq] : pair;
            if (key.Equals("body", StringComparison.OrdinalIgnoreCase))
                body = eq >= 0 ? Unescape(pair[(eq + 1)..]) : string.Empty;
        }
        return numbers.Count > 0 || !string.IsNullOrEmpty(body) ? new ExternalLink(true, numbers, body) : null;
    }

    private static bool TryNumber(string raw, out string number)
    {
        number = string.Empty;
        if (!HasValidEscapes(raw)) return false;
        var target = Unescape(raw);
        if (target.Contains("(0)", StringComparison.Ordinal)) return false;
        var digits = 0;
        var normalized = new System.Text.StringBuilder();
        foreach (var ch in target)
        {
            if (ch >= '0' && ch <= '9') { normalized.Append(ch); digits++; }
            else if (ch == '+' && normalized.Length == 0) normalized.Append(ch);
            else if (ch is not (' ' or '-' or '(' or ')' or '.')) return false;
        }
        if (digits is < 3 or > 20) return false;
        number = normalized.ToString();
        return true;
    }

    private static bool HasValidEscapes(string value)
    {
        for (var i = 0; i < value.Length; i++)
            if (value[i] == '%')
            {
                if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])) return false;
                i += 2;
            }
        return true;
    }

    // '+' stays '+' (RFC 3986), only %XX is decoded.
    private static string Unescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }
}
