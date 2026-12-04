using Sefirah.Data.Models;
using Sefirah.Utils;

namespace Sefirah.Services;

/// <summary>Who a dial was for, as claimed by the DialRequest. Kept in memory only, never logged.</summary>
public sealed record ContactContext(string RequestId, string Number, DialSource Source, string? DisplayName, CrmIdentity? Crm, Uri? ReturnUrl)
{
    /// <summary>Everything here comes from an unauthenticated link, so the UI always says so.</summary>
    public string Label => $"Podle odkazu (neověřeno): {SourceLabel} · {DisplayName ?? "bez jména"}";
    private string SourceLabel => Source switch
    {
        DialSource.HubSpot => "HubSpot",
        DialSource.Compass => "Compass",
        DialSource.Tel => "Odkaz tel:",
        DialSource.Apollo => "Apollo (stránka)",
        DialSource.Lusha => "Lusha (stránka)",
        _ => "Jiný zdroj"
    };
    public override string ToString() => Label;
}

public enum ContactContextMatch { None, Single, Multiple }

public sealed record ContactContextResolution(ContactContextMatch Match, IReadOnlyList<ContactContext> Candidates);

/// <summary>
/// In-memory context for recent dials. One match is shown, several matches require a user choice,
/// no match means the dial continues with the number only.
/// </summary>
public sealed class ContactContextStore(TimeProvider clock)
{
    public const int Capacity = 20;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(8);

    private readonly object gate = new();
    private readonly List<(ContactContext Context, DateTimeOffset StoredAt)> entries = [];

    public ContactContext? Current { get; private set; }

    public int Count { get { lock (gate) return entries.Count; } }

    /// <summary>Stores the explicit context of a validated request and makes it current.</summary>
    public ContactContext Remember(DialRequestV1 request)
    {
        var context = new ContactContext(request.RequestId, request.Number, request.Source, request.DisplayName, request.Crm, request.ReturnUrl);
        lock (gate)
        {
            Prune();
            entries.RemoveAll(e => SameIdentity(e.Context, context));
            entries.Add((context, clock.GetUtcNow()));
            if (entries.Count > Capacity) entries.RemoveRange(0, entries.Count - Capacity);
            Current = context;
        }
        return context;
    }

    /// <summary>Finds stored contexts for a number as candidates only: Current stays empty until the user picks one.</summary>
    public ContactContextResolution Resolve(string? number)
    {
        lock (gate)
        {
            Prune();
            var matches = string.IsNullOrWhiteSpace(number) ? [] : entries.Select(e => e.Context).Where(c => PhoneNumberUtils.IsMatch(c.Number, number)).ToList();
            var match = matches.Count switch { 0 => ContactContextMatch.None, 1 => ContactContextMatch.Single, _ => ContactContextMatch.Multiple };
            Current = null;
            return new(match, matches);
        }
    }

    /// <summary>Stored contexts for a number, read-only: unlike <see cref="Resolve"/> it leaves <see cref="Current"/> as it is (post-call draft).</summary>
    public IReadOnlyList<ContactContext> FindByNumber(string? number)
    {
        lock (gate)
        {
            Prune();
            return string.IsNullOrWhiteSpace(number) ? [] : entries.Select(e => e.Context).Where(c => PhoneNumberUtils.IsMatch(c.Number, number)).ToList();
        }
    }

    public bool Choose(ContactContext context)
    {
        lock (gate)
        {
            Prune();
            if (!entries.Any(e => e.Context == context)) return false;
            Current = context;
            return true;
        }
    }

    /// <summary>The CRM link for a context, re-validated against the allowlist at the moment of opening.</summary>
    public Uri? GetOpenUrl(ContactContext context) =>
        DialRequestParser.IsAllowedReturnUrl(context.ReturnUrl, context.Source, context.Crm) ? context.ReturnUrl : null;

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
            Current = null;
        }
    }

    private void Prune()
    {
        var cutoff = clock.GetUtcNow() - Retention;
        entries.RemoveAll(e => e.StoredAt <= cutoff);
        if (Current is not null && !entries.Any(e => e.Context == Current)) Current = null;
    }

    private static bool SameIdentity(ContactContext a, ContactContext b) =>
        a.Source == b.Source && PhoneNumberUtils.IsMatch(a.Number, b.Number) && a.Crm == b.Crm && (a.Crm is not null || a.DisplayName == b.DisplayName);
}
