using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Sefirah.Data.Models;

namespace Sefirah.Services.Integrations.Compass;

/// <summary>Compass's one outcome list ("Výsledek kontaktu", příručka §6). Always chosen by a person, never derived from duration.</summary>
public enum CompassOutcome { NotReached, Talked, Interested, NotInterested, MeetingBooked, Won }

public enum CompassTurn { Me, Client }

/// <summary>Optional follow-up step created with the entry (<c>next_step</c>: text ≤ 200, due today or later, who is on turn).
/// <see cref="DateOnly.MinValue"/> = no date chosen yet. Compass checks the date on arrival, so a step due today that is sent later is refused.</summary>
public sealed record CompassNextStep(string Text, DateOnly Due, CompassTurn Turn);

/// <summary>What the user saw and explicitly confirmed; <see cref="Text"/> is exactly what Compass will store.</summary>
public sealed record CompassCallConfirmation(CallEvent Event, CompassClient Client, CompassOutcome Outcome, string Note, CompassNextStep? NextStep, string Text, DateTimeOffset ConfirmedUtc);

public static class CompassOutcomeText
{
    public static string ToCzech(CompassOutcome outcome) => outcome switch
    {
        CompassOutcome.NotReached => "Nedovoláno",
        CompassOutcome.Talked => "Mluvili jsme",
        CompassOutcome.Interested => "Zájem",
        CompassOutcome.NotInterested => "Bez zájmu",
        CompassOutcome.MeetingBooked => "Schůzka domluvena",
        _ => "Vyhráno"
    };
}

/// <summary>
/// Post-call draft for Compass "Zapsat kontakt" (channel = call). No client is ever preselected. A client named by a dial context
/// (a <c>sefirah:dial</c> link, unauthenticated: any page can build it) is only offered as a choice, marked unverified. Otherwise the
/// user types a name or domain, Sefirah searches Compass, and the user picks one result; a search result is never selected
/// automatically, not even a single one. Nothing is sent until <see cref="Confirm"/> succeeds; nothing is trimmed silently (Compass refuses long texts too).
/// </summary>
public sealed class CompassCallDraft
{
    public const int MaxTextLength = 2000;
    public const int MaxNextStepLength = 200;

    private CompassCallDraft(CallEvent callEvent, CompassClient? dialContextClient)
    {
        Event = callEvent;
        DialContextClient = dialContextClient;
    }

    public CallEvent Event { get; }

    /// <summary>Client named by the dial link (unauthenticated: any page can build the link), offered but never preselected; null for tel: calls.</summary>
    public CompassClient? DialContextClient { get; }

    /// <summary>Results of the last search the user ran. Never selected automatically.</summary>
    public IReadOnlyList<CompassClient> SearchResults { get; private set; } = [];

    public CompassClient? SelectedClient { get; private set; }

    public CompassOutcome? Outcome { get; set; }

    public string Note { get; set; } = string.Empty;

    public CompassNextStep? NextStep { get; set; }

    public static CompassCallDraft Create(CallEvent callEvent, CompassClient? dialContextClient = null) => new(callEvent, dialContextClient);

    /// <summary>Shows new search results. A selection that came from the previous search is cleared; the dial context stays.</summary>
    public void SetSearchResults(IReadOnlyList<CompassClient> results)
    {
        SearchResults = results;
        if (SelectedClient is not null && SelectedClient != DialContextClient && !results.Contains(SelectedClient))
            SelectedClient = null;
    }

    /// <summary>The user's pick: only the dial context or one of the shown results. Returns false for anything else.</summary>
    public bool Select(CompassClient? client)
    {
        if (client is not null && client != DialContextClient && !SearchResults.Contains(client))
            return false;
        SelectedClient = client;
        return true;
    }

    /// <summary>Several clients were found and the user has not picked one.</summary>
    public bool RequiresClientChoice => SelectedClient is null && SearchResults.Count > 0;

    /// <summary>Exactly the text that will be stored in Compass.</summary>
    public string BuildText()
    {
        var lines = new List<string>
        {
            "Výsledek: " + (Outcome is { } outcome ? CompassOutcomeText.ToCzech(outcome) : "nevybrán"),
            $"Hovor {(Event.Direction == CallDirection.Outgoing ? "odchozí" : "příchozí")}, délka {FormatDuration(Event.DurationSeconds)} (zapsáno ze Sefirah)"
        };
        var note = Normalize(Note);
        if (note.Length > 0)
            lines.Add(note);
        return string.Join('\n', lines);
    }

    /// <summary>Czech reason why the draft cannot be confirmed yet; null when it can.</summary>
    public string? GetValidationError(DateOnly todayLocal)
    {
        if (SelectedClient is null)
            return SearchResults.Count > 0 ? "Vyberte klienta z nalezených."
                : DialContextClient is not null ? "Vyberte klienta z odkazu (neověřený), nebo ho vyhledejte v Compassu."
                : "Vyhledejte klienta v Compassu (název nebo doména) a vyberte ho.";
        if (Outcome is null)
            return "Vyberte výsledek hovoru.";
        var length = BuildText().Length;
        if (length > MaxTextLength)
            return $"Text má {length} znaků, Compass přijme nejvýš {MaxTextLength}. Zkraťte poznámku.";
        if (NextStep is { } step)
        {
            var text = Normalize(step.Text);
            if (text.Length == 0)
                return "Doplňte text dalšího kroku, nebo krok odeberte.";
            if (text.Length > MaxNextStepLength)
                return $"Další krok má {text.Length} znaků, nejvýš {MaxNextStepLength}.";
            if (step.Due == DateOnly.MinValue)
                return "Vyberte termín dalšího kroku.";
            if (step.Due < todayLocal)
                return "Termín dalšího kroku musí být dnes nebo později.";
        }
        return null;
    }

    /// <summary>Freezes the draft as the user's explicit confirmation. Throws <see cref="InvalidOperationException"/> when incomplete.</summary>
    public CompassCallConfirmation Confirm(DateTimeOffset nowUtc, DateOnly todayLocal)
    {
        if (GetValidationError(todayLocal) is { } error)
            throw new InvalidOperationException(error);
        var step = NextStep is { } s ? s with { Text = Normalize(s.Text) } : null;
        return new CompassCallConfirmation(Event, SelectedClient!, Outcome!.Value, Normalize(Note), step, BuildText(), nowUtc);
    }

    /// <summary>
    /// Idempotency key for <c>log_client_contact</c>: derived from the durable call key (no phone number) and the confirmation
    /// revision, so every retry and replay of one confirmation reuses it, and only a new confirmation after a rejection gets a new one.
    /// </summary>
    public static string IdempotencyKey(string durableKey, int revision) =>
        "sefirah-call-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(durableKey)))[..40].ToLowerInvariant()
        + "-r" + revision.ToString(CultureInfo.InvariantCulture);

    private static string Normalize(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    private static string FormatDuration(long seconds)
    {
        if (seconds < 60)
            return $"{Math.Max(seconds, 0)} s";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours} h {ts.Minutes} min" : $"{ts.Minutes} min {ts.Seconds} s";
    }
}
