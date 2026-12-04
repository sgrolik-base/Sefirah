namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>CRM record the number came from (DialRequest v1: portal + object type + object id).</summary>
public sealed partial record CrmIdentity(string System, string PortalId, string ObjectType, string ObjectId)
{
    public string Key => $"{System}:{PortalId}/{ObjectType}/{ObjectId}".ToLowerInvariant();
}

/// <summary>
/// What is known about a dialed person. Name and company must come from the source page/CRM;
/// a number typed by hand (source "manual") without a CRM identity is never turned into a contact.
/// </summary>
public sealed record ContactContext(
    string Number,
    string? Name,
    string? Company,
    string? Source,
    CrmIdentity? Crm = null,
    string? SourceUrl = null);

/// <summary>Concrete contact that would be created. Nothing is written until the user confirms it.</summary>
public sealed record ContactDraft(
    string DraftId,
    string IdentityKey,
    string E164Number,
    string DisplayName,
    string? Company,
    string GroupName,
    string Source,
    string? SourceUrl,
    CrmIdentity? Crm);

/// <summary>An existing Google contact whose number (and CRM identity, if known) matches.</summary>
public sealed record ContactMatch(string ResourceName, string? DisplayName, bool CreatedByApp = false);

public enum DraftStatus
{
    Disabled,
    MissingContext,
    InvalidNumber,
    ReconnectRequired,
    ReadyToCreate,
    ExistingMatch,
    MultipleMatches,
    AlreadyCreatedByApp,
    Uncertain,
    RateLimited,
    Unavailable,
    /// <summary>Name/company/source/CRM fields contain control or bidi characters or are too long.</summary>
    InvalidContext,
}

/// <param name="PendingKey">For <see cref="DraftStatus.Uncertain"/>: ledger key of the unresolved create, for an explicit release.</param>
public sealed record DraftResult(DraftStatus Status, ContactDraft? Draft, IReadOnlyList<ContactMatch> Matches, string? Code = null, string? PendingKey = null)
{
    public static DraftResult Of(DraftStatus status, string? code = null) => new(status, null, [], code);
}

public enum SaveStatus { Disabled, Created, AlreadyCreated, ReconnectRequired, RateLimited, Uncertain, Failed }

/// <param name="PendingKey">For <see cref="SaveStatus.Uncertain"/> with a Pending ledger entry: its key, for an explicit release.</param>
public sealed record SaveResult(SaveStatus Status, string? ResourceName = null, string? Code = null, string? PendingKey = null);

public enum UndoStatus { Disabled, Deleted, NotOwned, ReconnectRequired, Failed }

public sealed record UndoResult(UndoStatus Status, string? Code = null);

public enum ConnectStatus { NotConfigured, Connected, Cancelled, Failed }

public sealed record ConnectResult(ConnectStatus Status, string? Code = null);

public enum LedgerState { Pending, Created }

/// <summary>
/// Local record of a create this app attempted. Key is an unsalted SHA-256 of E.164 number + CRM key; NumberKey the
/// same hash of the number alone (dedupe across sources). This is pseudonymization only: a phone number space is small
/// enough to brute-force the hash, so treat the ledger file as personal data. Only resourceNames listed here may be undone.
/// </summary>
public sealed partial record ContactLedgerEntry(string Key, string DraftId, LedgerState State, string? ResourceName, DateTimeOffset UpdatedUtc, string? NumberKey = null);

/// <summary>Result of the loopback redirect of the OAuth installed-app flow. <paramref name="Iss"/>: RFC 9207 issuer, when the server sends it.</summary>
public sealed record AuthorizationCallback(string? Code, string? State, string? Error, string? Iss = null);

public sealed record GoogleHttpRequest(
    string Method,
    string Url,
    string? BearerToken = null,
    string? JsonBody = null,
    IReadOnlyDictionary<string, string>? Form = null);

public sealed record GoogleHttpResponse(int StatusCode, string Body);

/// <summary>Access token could not be obtained without a new interactive sign-in.</summary>
public sealed class ReconnectRequiredException() : Exception("Google sign-in required.");
