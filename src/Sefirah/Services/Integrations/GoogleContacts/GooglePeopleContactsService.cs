using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PhoneNumbers;
using Sefirah.Utils;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>
/// Google People API contact directory. Rules:
/// - disabled until the user enables it and enters a client ID; sign-in only via <see cref="GoogleOAuthClient.ConnectAsync"/>;
/// - dedupe by verified E.164 number (+ CRM identity when known); the local ledger also matches the number alone,
///   so another source/CRM record for the same number never creates a second contact; several matches go to the user;
/// - untrusted name/company/source/CRM fields are refused when they hold control/bidi characters or are too long;
/// - nothing is written by <see cref="PrepareDraftAsync"/>; create happens only in <see cref="ConfirmCreateAsync"/>;
/// - an interrupted create (timeout/5xx) is reconciled by searching for its draft marker, never re-POSTed blindly;
/// - undo deletes only resourceNames this app created (local ledger).
/// </summary>
public sealed partial class GooglePeopleContactsService(
    IGoogleContactsSettings settings,
    GoogleOAuthClient auth,
    IGoogleHttp http,
    IContactLedgerStore ledgerStore,
    TimeProvider time) : IContactsDirectory
{
    /// <summary>Agreed design (SPEC-Sefirah-auto-contacts 2026-11-10): group and "Name (Company)" display name.</summary>
    public const string GroupName = "base.com klienti";
    public const string CrmKeyField = "Sefirah CRM";
    public const string DraftKeyField = "Sefirah draft";
    private const string Api = "https://people.googleapis.com/v1/";
    private const string ReadMask = "names,phoneNumbers,userDefined";
    public const int MaxTextLength = 100;
    public const int MaxCrmPartLength = 64;
    public const int MaxUrlLength = 300;
    private static readonly PhoneNumberUtil PhoneUtil = PhoneNumberUtil.GetInstance();
    private static readonly HashSet<string> ContextSources = new(StringComparer.OrdinalIgnoreCase) { "hubspot", "compass", "lusha", "apollo" };

    private readonly SemaphoreSlim writeGate = new(1, 1);

    public GoogleOAuthClient Auth => auth;
    public bool IsEnabled => settings.GoogleContactsEnabled && auth.IsConfigured;
    public bool IsConnected => auth.IsConnected;
    public event EventHandler? AvailabilityChanged;

    /// <summary>Called by the settings UI after toggling, changing the client ID, connecting or disconnecting.</summary>
    public void NotifyAvailabilityChanged() => AvailabilityChanged?.Invoke(this, EventArgs.Empty);

    public async Task<DraftResult> PrepareDraftAsync(ContactContext context, CancellationToken cancellationToken)
    {
        if (!IsEnabled) return DraftResult.Of(DraftStatus.Disabled);
        var name = context.Name?.Trim();
        var source = context.Source?.Trim() ?? "";
        var company = string.IsNullOrWhiteSpace(context.Company) ? null : context.Company.Trim();
        // Untrusted page/CRM data: no control or bidi/format characters (fake lines in the confirmation), bounded length.
        if (!IsSafeText(name, MaxTextLength) || !IsSafeText(company, MaxTextLength) || !IsSafeText(source, MaxCrmPartLength)
            || context.Crm is { } c && !(IsSafeText(c.System, MaxCrmPartLength) && IsSafeText(c.PortalId, MaxCrmPartLength)
                && IsSafeText(c.ObjectType, MaxCrmPartLength) && IsSafeText(c.ObjectId, MaxCrmPartLength)))
            return DraftResult.Of(DraftStatus.InvalidContext);
        if (string.IsNullOrEmpty(name) || (context.Crm is null && !ContextSources.Contains(source)))
            return DraftResult.Of(DraftStatus.MissingContext);
        var e164 = ToVerifiedE164(context.Number);
        if (e164 is null) return DraftResult.Of(DraftStatus.InvalidNumber);

        var key = IdentityKey(e164, context.Crm);
        try
        {
            var own = await CheckLedgerAsync(key, IdentityKey(e164, null), e164, cancellationToken);
            if (own is not null) return own;

            var matches = FilterMatches(await SearchAsync(e164, cancellationToken), e164, context.Crm);
            if (matches.Count == 1) return new DraftResult(DraftStatus.ExistingMatch, null, matches);
            if (matches.Count > 1) return new DraftResult(DraftStatus.MultipleMatches, null, matches);
        }
        catch (ReconnectRequiredException) { return DraftResult.Of(DraftStatus.ReconnectRequired); }
        catch (RateLimitedException) { return DraftResult.Of(DraftStatus.RateLimited); }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or GoogleApiException) { return DraftResult.Of(DraftStatus.Unavailable, ex is GoogleApiException g ? g.Code : "TRANSPORT"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DraftResult.Of(DraftStatus.Unavailable, "LEDGER"); }

        var draft = new ContactDraft(
            Guid.NewGuid().ToString("N"), key, e164,
            company is null ? name : $"{name} ({company})",
            company, GroupName, source.Length > 0 ? source : context.Crm!.System,
            SanitizeSourceUrl(context.SourceUrl), context.Crm);
        return new DraftResult(DraftStatus.ReadyToCreate, draft, []);
    }

    public async Task<SaveResult> ConfirmCreateAsync(ContactDraft draft, CancellationToken cancellationToken)
    {
        if (!IsEnabled) return new SaveResult(SaveStatus.Disabled);
        await writeGate.WaitAsync(cancellationToken);
        string? existingPending = null;
        try
        {
            var numberKey = IdentityKey(draft.E164Number, null);
            var entry = FindEntry(Ledger(), draft.IdentityKey, numberKey);
            if (entry is { State: LedgerState.Created }) return new SaveResult(SaveStatus.AlreadyCreated, entry.ResourceName);
            if (entry is { State: LedgerState.Pending })
            {
                existingPending = entry.Key;
                var found = await ReconcileAsync(entry, draft.E164Number, cancellationToken);
                return found is null ? new SaveResult(SaveStatus.Uncertain, null, "UNRESOLVED", entry.Key) : new SaveResult(SaveStatus.Created, found);
            }

            var group = await ResolveGroupAsync(cancellationToken);
            // Token first: a token-endpoint failure means nothing was sent, so it must not leave a Pending entry.
            var token = await auth.GetAccessTokenAsync(cancellationToken);
            var createUrl = $"{Api}people:createContact?personFields={ReadMask}";
            var body = BuildPerson(draft, group).ToJsonString();
            var pending = new ContactLedgerEntry(draft.IdentityKey, draft.DraftId, LedgerState.Pending, null, time.GetUtcNow(), numberKey);
            Upsert(pending); // a ledger write failure throws here, before anything is sent
            GoogleHttpResponse response;
            try { response = await http.SendAsync(new GoogleHttpRequest("POST", createUrl, token, body), cancellationToken); }
            catch (Exception)
            {
                // Timeout, network loss or cancellation after sending: the server may have committed. Keep Pending.
                return new SaveResult(SaveStatus.Uncertain, null, "TRANSPORT", draft.IdentityKey);
            }
            if (response.StatusCode == 401)
            {
                // 401 = not processed. Refresh once and repeat once; a failed refresh means nothing was created.
                Remove(draft.IdentityKey);
                try { token = await auth.GetAccessTokenAsync(cancellationToken, forceRefresh: true); }
                catch (ReconnectRequiredException) { return new SaveResult(SaveStatus.ReconnectRequired); }
                catch (Exception ex) when (ex is TimeoutException or HttpRequestException) { return new SaveResult(SaveStatus.Failed, null, "TOKEN_TRANSPORT"); }
                Upsert(pending with { UpdatedUtc = time.GetUtcNow() });
                try { response = await http.SendAsync(new GoogleHttpRequest("POST", createUrl, token, body), cancellationToken); }
                catch (Exception) { return new SaveResult(SaveStatus.Uncertain, null, "TRANSPORT", draft.IdentityKey); }
            }

            switch (response.StatusCode)
            {
                case 200:
                    var resourceName = TryParse(response.Body)?["resourceName"]?.GetValue<string>();
                    if (resourceName is null || !ResourceNameRegex().IsMatch(resourceName)) return new SaveResult(SaveStatus.Uncertain, null, "NO_RESOURCE", draft.IdentityKey);
                    try { Upsert(pending with { State = LedgerState.Created, ResourceName = resourceName, UpdatedUtc = time.GetUtcNow() }); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* stays Pending; reconcile finds the marker later */ }
                    return new SaveResult(SaveStatus.Created, resourceName);
                case 429:
                    Remove(draft.IdentityKey);
                    return new SaveResult(SaveStatus.RateLimited, null, "HTTP_429");
                case 401:
                    Remove(draft.IdentityKey);
                    return new SaveResult(SaveStatus.ReconnectRequired, null, "HTTP_401");
                case >= 400 and < 500:
                    Remove(draft.IdentityKey);
                    return new SaveResult(SaveStatus.Failed, null, $"HTTP_{response.StatusCode}");
                default:
                    return new SaveResult(SaveStatus.Uncertain, null, $"HTTP_{response.StatusCode}", draft.IdentityKey);
            }
        }
        catch (ReconnectRequiredException) { return new SaveResult(SaveStatus.ReconnectRequired); }
        catch (RateLimitedException) { return new SaveResult(SaveStatus.RateLimited, null, "HTTP_429"); }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or GoogleApiException)
        {
            // Failure before the create request (group lookup, token, reconcile search): nothing new was sent.
            var code = ex is GoogleApiException g ? g.Code : "TRANSPORT";
            return existingPending is null ? new SaveResult(SaveStatus.Failed, null, code) : new SaveResult(SaveStatus.Uncertain, null, code, existingPending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ledger unreadable/unwritable: never create without it.
            return new SaveResult(SaveStatus.Failed, null, "LEDGER");
        }
        finally { writeGate.Release(); }
    }

    public void ReleaseUncertain(string pendingKey)
    {
        if (Ledger().Any(e => e.Key == pendingKey && e.State == LedgerState.Pending)) Remove(pendingKey);
    }

    public async Task<UndoResult> UndoAsync(string resourceName, CancellationToken cancellationToken)
    {
        if (!IsEnabled) return new UndoResult(UndoStatus.Disabled);
        try
        {
            var entry = Ledger().FirstOrDefault(e => e.State == LedgerState.Created && e.ResourceName == resourceName);
            if (entry is null || !ResourceNameRegex().IsMatch(resourceName)) return new UndoResult(UndoStatus.NotOwned);
            var response = await SendAuthorizedAsync("DELETE", $"{Api}{resourceName}:deleteContact", null, cancellationToken);
            if (response.StatusCode is 200 or 404)
            {
                Remove(entry.Key);
                return new UndoResult(UndoStatus.Deleted);
            }
            return new UndoResult(UndoStatus.Failed, $"HTTP_{response.StatusCode}");
        }
        catch (ReconnectRequiredException) { return new UndoResult(UndoStatus.ReconnectRequired); }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException) { return new UndoResult(UndoStatus.Failed, "TRANSPORT"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new UndoResult(UndoStatus.Failed, "LEDGER"); }
    }

    /// <summary>Exact identity first, then any entry for the same number (other/missing CRM identity): one number, one created contact.</summary>
    private static ContactLedgerEntry? FindEntry(List<ContactLedgerEntry> ledger, string key, string numberKey) =>
        ledger.FirstOrDefault(e => e.Key == key) ?? ledger.FirstOrDefault(e => e.Key == numberKey || e.NumberKey == numberKey);

    private async Task<DraftResult?> CheckLedgerAsync(string key, string numberKey, string e164, CancellationToken cancellationToken)
    {
        var entry = FindEntry(Ledger(), key, numberKey);
        if (entry is null) return null;
        if (entry.State == LedgerState.Created)
            return new DraftResult(DraftStatus.AlreadyCreatedByApp, null, [new ContactMatch(entry.ResourceName!, null, true)]);
        await writeGate.WaitAsync(cancellationToken);
        try
        {
            var found = await ReconcileAsync(entry, e164, cancellationToken);
            return found is null
                ? new DraftResult(DraftStatus.Uncertain, null, [], "UNRESOLVED", entry.Key)
                : new DraftResult(DraftStatus.AlreadyCreatedByApp, null, [new ContactMatch(found, null, true)]);
        }
        finally { writeGate.Release(); }
    }

    /// <summary>Looks for the contact created by an interrupted request (draft marker). Never re-sends the create.</summary>
    private async Task<string?> ReconcileAsync(ContactLedgerEntry entry, string e164, CancellationToken cancellationToken)
    {
        foreach (var person in await SearchAsync(e164, cancellationToken))
        {
            var marker = UserDefined(person, DraftKeyField);
            var resourceName = person["resourceName"]?.GetValue<string>();
            if (marker == entry.DraftId && resourceName is not null && ResourceNameRegex().IsMatch(resourceName))
            {
                Upsert(entry with { State = LedgerState.Created, ResourceName = resourceName, UpdatedUtc = time.GetUtcNow() });
                return resourceName;
            }
        }
        return null;
    }

    private async Task<List<JsonObject>> SearchAsync(string e164, CancellationToken cancellationToken)
    {
        // People API requires an empty warm-up query before searchContacts returns fresh results.
        await GetJsonAsync($"{Api}people:searchContacts?query=&readMask={ReadMask}", cancellationToken);
        var json = await GetJsonAsync($"{Api}people:searchContacts?query={Uri.EscapeDataString(e164)}&readMask={ReadMask}&pageSize=30", cancellationToken);
        return json?["results"]?.AsArray().Select(r => r?["person"] as JsonObject).OfType<JsonObject>().ToList() ?? [];
    }

    private static List<ContactMatch> FilterMatches(List<JsonObject> people, string e164, CrmIdentity? crm)
    {
        var byNumber = people.Where(p => p["phoneNumbers"]?.AsArray().Any(n =>
                PhoneNumberUtils.Normalize(PhoneNumberUtils.CleanDialInput(n?["canonicalForm"]?.GetValue<string>() ?? n?["value"]?.GetValue<string>())) == e164) == true)
            .ToList();
        if (crm is not null)
        {
            var sameCrm = byNumber.Where(p => UserDefined(p, CrmKeyField) == crm.Key).ToList();
            if (sameCrm.Count == 1) byNumber = sameCrm;
        }
        return byNumber
            .Select(p => new ContactMatch(p["resourceName"]?.GetValue<string>() ?? "", p["names"]?[0]?["displayName"]?.GetValue<string>()))
            .Where(m => m.ResourceName.Length > 0)
            .ToList();
    }

    private async Task<string> ResolveGroupAsync(CancellationToken cancellationToken)
    {
        var list = await GetJsonAsync($"{Api}contactGroups?groupFields=name&pageSize=1000", cancellationToken);
        var existing = list?["contactGroups"]?.AsArray()
            .FirstOrDefault(g => string.Equals(g?["name"]?.GetValue<string>(), GroupName, StringComparison.Ordinal))?["resourceName"]?.GetValue<string>();
        if (existing is not null) return existing;

        var body = new JsonObject { ["contactGroup"] = new JsonObject { ["name"] = GroupName } }.ToJsonString();
        var response = await SendAuthorizedAsync("POST", $"{Api}contactGroups", body, cancellationToken);
        if (response.StatusCode == 429) throw new RateLimitedException();
        if (response.StatusCode != 200) throw new GoogleApiException($"GROUP_HTTP_{response.StatusCode}");
        return TryParse(response.Body)?["resourceName"]?.GetValue<string>() ?? throw new GoogleApiException("GROUP_NO_RESOURCE");
    }

    private static JsonObject BuildPerson(ContactDraft draft, string groupResourceName)
    {
        var userDefined = new JsonArray(
            new JsonObject { ["key"] = "Source", ["value"] = draft.Source },
            new JsonObject { ["key"] = DraftKeyField, ["value"] = draft.DraftId });
        if (draft.SourceUrl is not null) userDefined.Add((JsonNode)new JsonObject { ["key"] = "Source URL", ["value"] = draft.SourceUrl });
        if (draft.Crm is not null) userDefined.Add((JsonNode)new JsonObject { ["key"] = CrmKeyField, ["value"] = draft.Crm.Key });

        var person = new JsonObject
        {
            ["names"] = new JsonArray(new JsonObject { ["unstructuredName"] = draft.DisplayName }),
            ["phoneNumbers"] = new JsonArray(new JsonObject { ["value"] = draft.E164Number, ["type"] = "work" }),
            ["userDefined"] = userDefined,
            ["memberships"] = new JsonArray(new JsonObject
            {
                ["contactGroupMembership"] = new JsonObject { ["contactGroupResourceName"] = groupResourceName }
            }),
        };
        if (draft.Company is not null) person["organizations"] = new JsonArray(new JsonObject { ["name"] = draft.Company });
        return person;
    }

    private async Task<JsonNode?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        var response = await SendAuthorizedAsync("GET", url, null, cancellationToken);
        if (response.StatusCode == 429) throw new RateLimitedException();
        if (response.StatusCode == 401) throw new ReconnectRequiredException();
        if (response.StatusCode != 200) throw new GoogleApiException($"HTTP_{response.StatusCode}");
        return TryParse(response.Body);
    }

    /// <summary>Sends with a bearer token; on 401 refreshes once and repeats once (401 means the request was not processed).</summary>
    private async Task<GoogleHttpResponse> SendAuthorizedAsync(string method, string url, string? json, CancellationToken cancellationToken)
    {
        var token = await auth.GetAccessTokenAsync(cancellationToken);
        var response = await http.SendAsync(new GoogleHttpRequest(method, url, token, json), cancellationToken);
        if (response.StatusCode != 401) return response;
        token = await auth.GetAccessTokenAsync(cancellationToken, forceRefresh: true);
        return await http.SendAsync(new GoogleHttpRequest(method, url, token, json), cancellationToken);
    }

    /// <summary>Unsalted SHA-256: pseudonymization only (phone numbers are brute-forceable), not protection.</summary>
    private static string IdentityKey(string e164, CrmIdentity? crm) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{e164}|{crm?.Key}")));

    private static string? UserDefined(JsonObject person, string key) =>
        person["userDefined"]?.AsArray().FirstOrDefault(u => u?["key"]?.GetValue<string>() == key)?["value"]?.GetValue<string>();

    /// <summary>
    /// E.164 only for numbers with an explicit international prefix ('+' or '00') that libphonenumber deems possible.
    /// A national-format number is refused instead of being guessed from the Windows region.
    /// </summary>
    private static string? ToVerifiedE164(string? raw)
    {
        var cleaned = PhoneNumberUtils.CleanDialInput(raw);
        if (cleaned.StartsWith("00", StringComparison.Ordinal)) cleaned = "+" + cleaned[2..];
        if (!cleaned.StartsWith('+')) return null;
        try
        {
            var parsed = PhoneUtil.Parse(cleaned, "ZZ");
            if (!PhoneUtil.IsPossibleNumber(parsed)) return null;
            var e164 = PhoneUtil.Format(parsed, PhoneNumberFormat.E164);
            return E164Regex().IsMatch(e164) ? e164 : null;
        }
        catch (NumberParseException) { return null; }
    }

    /// <summary>Empty is allowed; otherwise bounded length and no control/format (CR/LF, bidi override, zero-width) characters.</summary>
    private static bool IsSafeText(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) || (value.Length <= maxLength && !value.Any(ch =>
            char.IsControl(ch) || CharUnicodeInfo.GetUnicodeCategory(ch) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator));

    /// <summary>https only, without user info, query and fragment (they can carry tokens/session IDs), bounded length.</summary>
    private static string? SanitizeSourceUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
        var clean = $"{u.Scheme}://{u.Authority}{u.AbsolutePath}";
        return clean.Length <= MaxUrlLength ? clean : null;
    }

    private static JsonNode? TryParse(string body)
    {
        try { return JsonNode.Parse(body); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private List<ContactLedgerEntry> Ledger() => ledgerStore.Load().ToList();

    private void Upsert(ContactLedgerEntry entry)
    {
        var entries = Ledger();
        entries.RemoveAll(e => e.Key == entry.Key);
        entries.Add(entry);
        ledgerStore.Save(entries);
    }

    private void Remove(string key)
    {
        var entries = Ledger();
        if (entries.RemoveAll(e => e.Key == key) > 0) ledgerStore.Save(entries);
    }

    [GeneratedRegex(@"^\+[1-9]\d{6,14}$")]
    private static partial Regex E164Regex();

    [GeneratedRegex(@"^people/[A-Za-z0-9_-]+$")]
    private static partial Regex ResourceNameRegex();

    private sealed class RateLimitedException() : Exception("Rate limited.");

    private sealed class GoogleApiException(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }
}
