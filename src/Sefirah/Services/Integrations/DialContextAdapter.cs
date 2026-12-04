using Sefirah.Data.Models;
using Sefirah.Utils;
using DialContext = Sefirah.Services.ContactContext;
using Google = Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.Services.Integrations;

/// <summary>
/// The one mapping from the F08 dial context (a parsed DialRequest v1, unauthenticated: any page can build the link) to the
/// F12 Google Contacts context and the F10 HubSpot association target. Nothing here trusts the link: the Google draft still
/// needs the user's confirmation, and a HubSpot record from the link becomes a candidate only after a read-only check in the
/// configured portal (<see cref="HubSpot.HubSpotContactLookup.GetRecordAsync"/>).
/// </summary>
public static class DialContextAdapter
{
    /// <summary>HubSpot object type of a DialRequest (<c>0-1</c>/<c>contact</c>, <c>0-2</c>/<c>company</c>, <c>0-3</c>/<c>deal</c>).</summary>
    public static bool TryParseHubSpotType(string? type, out CrmObjectType objectType)
    {
        switch (type)
        {
            case "0-1" or "contact": objectType = CrmObjectType.Contact; return true;
            case "0-2" or "company": objectType = CrmObjectType.Company; return true;
            case "0-3" or "deal": objectType = CrmObjectType.Deal; return true;
            default: objectType = default; return false;
        }
    }

    /// <summary>
    /// Google Contacts context for a dial, or null when there is nothing to save: no context, no name in the link (the CRM
    /// extension deliberately sends none) or no CRM source (tel: links). Company is not part of DialRequest v1.
    /// </summary>
    public static Google.ContactContext? ToGoogleContact(DialContext? context)
    {
        if (context is null || string.IsNullOrWhiteSpace(context.DisplayName))
            return null;
        var system = context.Source switch
        {
            DialSource.HubSpot => "hubspot",
            DialSource.Compass => "compass",
            _ => null
        };
        if (system is null)
            return null;

        Google.CrmIdentity? crm = null;
        if (context.Crm is { } c)
        {
            var type = context.Source == DialSource.HubSpot && TryParseHubSpotType(c.ObjectType, out var parsed)
                ? parsed.ToString().ToLowerInvariant()
                : c.ObjectType;
            crm = new Google.CrmIdentity(system, c.PortalId ?? string.Empty, type, c.ObjectId);
        }
        var url = context.ReturnUrl is not null && DialRequestParser.IsAllowedReturnUrl(context.ReturnUrl, context.Source, context.Crm)
            ? context.ReturnUrl.ToString()
            : null;
        return new Google.ContactContext(context.Number, context.DisplayName.Trim(), null, system, crm, url);
    }

    /// <summary>
    /// The HubSpot record named by the stored dial contexts of a number, when exactly one distinct record is named; otherwise null
    /// (several records: the user picks from the phone matches).
    /// </summary>
    public static (string PortalId, CrmObjectType Type, string ObjectId)? HubSpotRecordFor(IReadOnlyList<DialContext> contexts)
    {
        var records = new List<(string, CrmObjectType, string)>();
        foreach (var context in contexts)
        {
            if (context.Source != DialSource.HubSpot || context.Crm is not { PortalId: { Length: > 0 } portal } crm || !TryParseHubSpotType(crm.ObjectType, out var type))
                continue;
            var record = (portal, type, crm.ObjectId);
            if (!records.Contains(record))
                records.Add(record);
        }
        return records.Count == 1 ? records[0] : null;
    }

    /// <summary>
    /// The Compass client named by the stored dial contexts of a number (<c>sefirah:dial</c> from a Compass client page), when exactly
    /// one distinct client is named; otherwise null. A plain <c>tel:</c> call stores no context, so the user searches and picks instead.
    /// Unverified: the link is unauthenticated, and it is not known whether the id in the Compass client URL is the HubSpot company id
    /// <c>log_client_contact</c> expects. The draft therefore only offers it as a choice marked "z odkazu (neověřeno)", never preselected.
    /// </summary>
    public static Compass.CompassClient? CompassClientFor(IReadOnlyList<DialContext> contexts)
    {
        var found = contexts
            .Where(c => c.Source == DialSource.Compass && c.Crm is { ObjectType: "client" })
            .GroupBy(c => c.Crm!.ObjectId)
            .ToList();
        if (found.Count != 1)
            return null;
        var name = found[0].Select(c => c.DisplayName?.Trim()).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        return new Compass.CompassClient(found[0].Key, name ?? "Klient " + found[0].Key, "z odkazu (neověřeno)");
    }

    /// <summary>
    /// Post-call draft with the verified link record as the preselected dial context (shown as "z odkazu"); the same record found
    /// by phone is not listed twice. Without a verified record the draft is built from the phone matches only.
    /// </summary>
    public static CallWriteDraft CreateDraft(CallEvent callEvent, IReadOnlyList<CrmTarget> phoneMatches, CrmTarget? verifiedDialRecord)
    {
        if (verifiedDialRecord is null)
            return CallWriteDraft.Create(callEvent, phoneMatches);
        var others = phoneMatches
            .Where(m => !(m.PortalId == verifiedDialRecord.PortalId && m.ObjectType == verifiedDialRecord.ObjectType && m.ObjectId == verifiedDialRecord.ObjectId))
            .ToList();
        return CallWriteDraft.Create(callEvent, others, verifiedDialRecord);
    }
}
