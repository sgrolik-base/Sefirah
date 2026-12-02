using System.Globalization;
using Sefirah.Data.Models;

namespace Sefirah.Services.Integrations;

/// <param name="StartLocal">Call start in the time zone the user reads the note in.</param>
/// <param name="Outcome">Chosen by the user; null = not chosen yet (never guessed from duration).</param>
public sealed record CompassNoteInput(
    string? ContactName,
    string? Company,
    CallDirection Direction,
    DateTimeOffset StartLocal,
    long DurationSeconds,
    CallBusinessOutcome? Outcome,
    string? Note);

/// <summary>
/// F11: ready-to-paste text for Compass "Zapsat kontakt" plus a link to open Compass. Compass has no documented write API,
/// so Sefirah only copies the text and opens the link; the user writes the record in Compass.
/// </summary>
public static class CompassNoteFormatter
{
    public const string CompassHost = "compass.basetools.cz";
    private static readonly Uri DefaultLink = new("https://" + CompassHost + "/");

    public static string Format(CompassNoteInput input)
    {
        var lines = new List<string>
        {
            $"Hovor – {(input.Direction == CallDirection.Outgoing ? "odchozí" : "příchozí")}, " +
            $"{input.StartLocal.ToString("d. M. yyyy H:mm", CultureInfo.InvariantCulture)}, délka {FormatDuration(input.DurationSeconds)}"
        };

        var name = input.ContactName?.Trim();
        var company = input.Company?.Trim();
        var contact = (string.IsNullOrEmpty(name), string.IsNullOrEmpty(company)) switch
        {
            (false, false) => $"{name} ({company})",
            (false, true) => name,
            (true, false) => company,
            _ => null
        };
        if (contact is not null)
            lines.Add("Kontakt: " + contact);

        lines.Add("Výsledek: " + (input.Outcome is { } outcome ? CallBusinessOutcomeText.ToCzech(outcome) : "nevybrán"));

        var note = input.Note?.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (!string.IsNullOrEmpty(note))
            lines.Add("Poznámka: " + note);

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Link to open after copying. Only an https URL on the Compass host (no user info, default port) is kept; anything else falls
    /// back to the Compass home page. The record URL format of Compass is not documented, so callers pass a URL they already have.
    /// </summary>
    public static Uri GetLink(string? recordUrl)
    {
        if (Uri.TryCreate(recordUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.Equals(uri.Host, CompassHost, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo))
            return uri;
        return DefaultLink;
    }

    private static string FormatDuration(long seconds)
    {
        if (seconds < 60)
            return $"{Math.Max(seconds, 0)} s";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours} h {ts.Minutes} min {ts.Seconds} s"
            : $"{ts.Minutes} min {ts.Seconds} s";
    }
}
