// Synthetic data only. The formatter only builds text and a link; nothing is written to Compass.
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;

static class CompassNoteChecks
{
    public static void Run(Action<string, bool> check)
    {
        var start = new DateTimeOffset(2026, 12, 2, 14, 5, 0, TimeSpan.FromHours(1));
        var full = CompassNoteFormatter.Format(new CompassNoteInput(
            "Žluťoučký Kůň", "Pěl ďábelské ódy s.r.o.", CallDirection.Outgoing, start, 200,
            CallBusinessOutcome.Meeting, "Schůzka ve čtvrtek\r\nposlat ceník € 100"));
        var lines = full.Split('\n');
        check("compass note header has direction, local time and duration", lines[0] == "Hovor – odchozí, 2. 12. 2026 14:05, délka 3 min 20 s");
        check("compass note keeps unicode contact and company", lines.Contains("Kontakt: Žluťoučký Kůň (Pěl ďábelské ódy s.r.o.)"));
        check("compass note has human outcome", lines.Contains("Výsledek: Domluvena schůzka"));
        check("compass note normalizes line breaks", !full.Contains('\r') && full.Contains("Poznámka: Schůzka ve čtvrtek\nposlat ceník € 100"));

        var empty = CompassNoteFormatter.Format(new CompassNoteInput(null, "  ", CallDirection.Incoming, start, 0, null, "   "));
        check("compass note with empty fields has no empty labels", !empty.Contains("Kontakt:") && !empty.Contains("Poznámka:") && !empty.Contains("null"));
        check("compass note marks missing outcome instead of guessing", empty.Contains("Výsledek: nevybrán"));
        check("compass note zero duration is technical only", empty.StartsWith("Hovor – příchozí, 2. 12. 2026 14:05, délka 0 s"));
        var companyOnly = CompassNoteFormatter.Format(new CompassNoteInput("", "Firma Test", CallDirection.Outgoing, start, 59, CallBusinessOutcome.NotReached, null));
        check("compass note company without name", companyOnly.Contains("Kontakt: Firma Test") && companyOnly.Contains("délka 59 s") && companyOnly.Contains("Výsledek: Nedovoláno"));
        check("compass note has no trailing newline", !full.EndsWith('\n'));

        check("compass link default", CompassNoteFormatter.GetLink(null).AbsoluteUri == "https://compass.basetools.cz/");
        check("compass link keeps allowlisted https record URL", CompassNoteFormatter.GetLink("https://compass.basetools.cz/klient/123").AbsoluteUri == "https://compass.basetools.cz/klient/123");
        foreach (var bad in new[] { "http://compass.basetools.cz/x", "https://evil.example/compass.basetools.cz", "https://compass.basetools.cz.evil.example/", "javascript:alert(1)", "https://user@compass.basetools.cz:8443/", "not a url" })
            check("compass link rejects " + bad, CompassNoteFormatter.GetLink(bad).AbsoluteUri == "https://compass.basetools.cz/");
    }
}
