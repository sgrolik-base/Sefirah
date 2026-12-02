namespace Sefirah.Utils;

/// <summary>CSV cell encoding for untrusted text (contact names come from the phone and can be set by anyone).</summary>
public static class CsvSafety
{
    /// <summary>
    /// Neutralises spreadsheet formula injection (cells starting with = + - @ tab or CR get a leading apostrophe),
    /// then applies RFC 4180 quoting.
    /// </summary>
    public static string Cell(string? value)
    {
        value ??= string.Empty;
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
