namespace Sefirah.Data.Models;

/// <summary>
/// Where a DialRequest v1 claims to come from. A hint only: a URI never proves its origin.
/// Apollo and Lusha (F14) carry only a number and a name read from the open page: never a CRM identity or a return URL.
/// </summary>
public enum DialSource { HubSpot, Compass, Tel, Other, Apollo, Lusha }

/// <summary>CRM record reference: HubSpot portal + object type + object id, or a Compass client id.</summary>
public sealed record CrmIdentity(string? PortalId, string ObjectType, string ObjectId);

/// <summary>Validated DialRequest v1 carried over the sefirah:dial protocol activation.</summary>
public sealed record DialRequestV1(
    string RequestId,
    string Number,
    DialSource Source,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    CrmIdentity? Crm,
    string? DisplayName,
    Uri? ReturnUrl);
