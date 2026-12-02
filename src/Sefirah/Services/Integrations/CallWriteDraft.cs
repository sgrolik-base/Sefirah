using Sefirah.Data.Models;

namespace Sefirah.Services.Integrations;

/// <summary>Business result of a call. Always chosen by a person; never derived from duration or call type.</summary>
public enum CallBusinessOutcome { NotReached, Talked, Meeting, NotInterested, Other }

public enum CrmObjectType { Contact, Company, Deal }

/// <summary>CRM record a call is associated with: portal + object type + object id (F08 identity). DisplayName is UI-only.</summary>
public sealed record CrmTarget(string PortalId, CrmObjectType ObjectType, string ObjectId, string DisplayName);

/// <summary>What the user saw and explicitly confirmed. Only a confirmation can be written to a CRM.</summary>
public sealed record CallWriteConfirmation(CallEvent Event, CrmTarget Target, CallBusinessOutcome Outcome, string Note, DateTimeOffset ConfirmedUtc);

public static class CallBusinessOutcomeText
{
    public static string ToCzech(CallBusinessOutcome outcome) => outcome switch
    {
        CallBusinessOutcome.NotReached => "Nedovoláno",
        CallBusinessOutcome.Talked => "Mluvili jsme",
        CallBusinessOutcome.Meeting => "Domluvena schůzka",
        CallBusinessOutcome.NotInterested => "Bez zájmu",
        _ => "Jiný výsledek"
    };
}

/// <summary>
/// Editable post-call draft (F10). Starts without an outcome; the association target is preselected only when it is unambiguous
/// (explicit dial context, or exactly one CRM match for the number). Nothing is written until <see cref="Confirm"/> succeeds.
/// </summary>
public sealed class CallWriteDraft
{
    private CallWriteDraft(CallEvent callEvent, IReadOnlyList<CrmTarget> candidates, CrmTarget? dialContext)
    {
        Event = callEvent;
        Candidates = dialContext is null || candidates.Contains(dialContext) ? candidates : [dialContext, .. candidates];
        DialContext = dialContext;
        SelectedTarget = dialContext ?? (candidates.Count == 1 ? candidates[0] : null);
    }

    public CallEvent Event { get; }

    /// <summary>Every record the target may be chosen from (dial context first, then phone matches).</summary>
    public IReadOnlyList<CrmTarget> Candidates { get; }

    public CrmTarget? DialContext { get; }

    public CrmTarget? SelectedTarget { get; set; }

    public CallBusinessOutcome? Outcome { get; set; }

    public string Note { get; set; } = string.Empty;

    public static CallWriteDraft Create(CallEvent callEvent, IReadOnlyList<CrmTarget> phoneMatches, CrmTarget? dialContext = null) =>
        new(callEvent, phoneMatches, dialContext);

    /// <summary>True when several records share the number and the user has not picked one.</summary>
    public bool RequiresTargetChoice => SelectedTarget is null && Candidates.Count > 1;

    /// <summary>Czech reason why the draft cannot be confirmed yet; null when it can.</summary>
    public string? ValidationError
    {
        get
        {
            if (Candidates.Count == 0)
                return "K číslu nebyl v CRM nalezen žádný záznam.";
            if (SelectedTarget is null)
                return "Vyberte záznam, ke kterému se hovor zapíše.";
            if (!Candidates.Contains(SelectedTarget))
                return "Vybraný záznam není mezi nalezenými.";
            if (Outcome is null)
                return "Vyberte výsledek hovoru.";
            return null;
        }
    }

    /// <summary>Freezes the draft as the user's explicit confirmation. Throws <see cref="InvalidOperationException"/> when incomplete.</summary>
    public CallWriteConfirmation Confirm(DateTimeOffset nowUtc)
    {
        if (ValidationError is { } error)
            throw new InvalidOperationException(error);
        return new CallWriteConfirmation(Event, SelectedTarget!, Outcome!.Value, (Note ?? string.Empty).Trim(), nowUtc);
    }
}
