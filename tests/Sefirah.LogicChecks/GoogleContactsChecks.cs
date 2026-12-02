// Fakes only: no real Google endpoint is contacted. Phone numbers are synthetic (+420 000 000 xxx).
using System.Text.Json.Nodes;
using Sefirah.Services.Integrations.GoogleContacts;

static class GoogleContactsChecks
{
    const string Number = "+420 000 000 101";
    const string E164 = "+420000000101";

    internal sealed class FakeSettings : IGoogleContactsSettings
    {
        public bool GoogleContactsEnabled { get; set; }
        public string GoogleContactsClientId { get; set; } = string.Empty;
    }

    internal sealed class FakeSecrets : ISecretStore
    {
        public readonly Dictionary<string, string> Values = [];
        public bool IsAvailable => true;
        public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => Values[key] = value;
        public void Remove(string key) => Values.Remove(key);
    }

    internal sealed class FakeLedgerStore : IContactLedgerStore
    {
        public List<ContactLedgerEntry> Entries = [];
        public Exception? Fault;
        public IReadOnlyList<ContactLedgerEntry> Load() => Fault is null ? Entries.ToList() : throw Fault;
        public void Save(IReadOnlyList<ContactLedgerEntry> entries) { if (Fault is not null) throw Fault; Entries = entries.ToList(); }
    }

    internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class FakeBrowser : IBrowserLauncher
    {
        public List<Uri> Opened = [];
        public Task<bool> OpenAsync(Uri uri) { Opened.Add(uri); return Task.FromResult(true); }
    }

    sealed class ThrowingBrowser : IBrowserLauncher
    {
        public Task<bool> OpenAsync(Uri uri) => throw new InvalidOperationException("launcher failed");
    }

    /// <summary>Waits like the real loopback listener until its token is cancelled.</summary>
    sealed class WaitingReceiver : IAuthorizationCodeReceiver
    {
        public string RedirectUri => "http://127.0.0.1:49153/";
        public CancellationToken Token;
        public async Task<AuthorizationCallback> WaitForCallbackAsync(Uri authorizationUrl, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new AuthorizationCallback(null, null, "unreachable");
        }
    }

    internal sealed class FakeReceiver(Func<string, AuthorizationCallback> respond) : IAuthorizationCodeReceiver
    {
        public string RedirectUri => "http://127.0.0.1:49152/";
        public string? LastAuthUrl;
        public Task<AuthorizationCallback> WaitForCallbackAsync(Uri authorizationUrl, CancellationToken cancellationToken)
        {
            LastAuthUrl = authorizationUrl.ToString();
            var state = System.Web.HttpUtility.ParseQueryString(authorizationUrl.Query)["state"] ?? "";
            return Task.FromResult(respond(state));
        }
    }

    /// <summary>Scripted Google endpoint. Each handler can return a response or throw to simulate a timeout.</summary>
    internal sealed class FakeGoogle : IGoogleHttp
    {
        public readonly List<GoogleHttpRequest> Requests = [];
        public List<JsonObject> People = [];
        public List<JsonObject> Groups = [new JsonObject { ["resourceName"] = "contactGroups/g1", ["name"] = "base.com klienti" }];
        public Queue<Func<GoogleHttpRequest, GoogleHttpResponse>> CreateScript = new();
        public Func<GoogleHttpRequest, GoogleHttpResponse>? TokenHandler;
        public Func<GoogleHttpRequest, GoogleHttpResponse>? RevokeHandler;
        public int Count(string method, string fragment) => Requests.Count(r => r.Method == method && r.Url.Contains(fragment));
        int next = 1;

        public Task<GoogleHttpResponse> SendAsync(GoogleHttpRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Url.StartsWith("https://oauth2.googleapis.com/token"))
                return Task.FromResult(TokenHandler?.Invoke(request) ?? Json(200, new JsonObject { ["access_token"] = "fresh-access", ["expires_in"] = 3600 }));
            if (request.Url.StartsWith("https://oauth2.googleapis.com/revoke"))
                return Task.FromResult(RevokeHandler?.Invoke(request) ?? new GoogleHttpResponse(200, "{}"));
            if (request.BearerToken is null) return Task.FromResult(new GoogleHttpResponse(401, "{}"));
            if (request.Method == "GET" && request.Url.Contains("people:searchContacts"))
            {
                var query = System.Web.HttpUtility.ParseQueryString(new Uri(request.Url).Query)["query"] ?? "";
                var results = new JsonArray();
                if (query.Length > 0)
                    foreach (var p in People) results.Add(new JsonObject { ["person"] = p.DeepClone() });
                return Task.FromResult(Json(200, new JsonObject { ["results"] = results }));
            }
            if (request.Method == "GET" && request.Url.Contains("/contactGroups"))
            {
                var arr = new JsonArray();
                foreach (var g in Groups) arr.Add(g.DeepClone());
                return Task.FromResult(Json(200, new JsonObject { ["contactGroups"] = arr }));
            }
            if (request.Method == "POST" && request.Url.Contains("/contactGroups"))
            {
                var g = new JsonObject { ["resourceName"] = "contactGroups/new", ["name"] = JsonNode.Parse(request.JsonBody!)!["contactGroup"]!["name"]!.GetValue<string>() };
                Groups.Add(g);
                return Task.FromResult(Json(200, (JsonObject)g.DeepClone()));
            }
            if (request.Method == "POST" && request.Url.Contains("people:createContact"))
            {
                if (CreateScript.Count > 0) return Task.FromResult(CreateScript.Dequeue()(request));
                return Task.FromResult(Store(request));
            }
            if (request.Method == "DELETE" && request.Url.Contains(":deleteContact"))
            {
                var rn = request.Url["https://people.googleapis.com/v1/".Length..request.Url.IndexOf(":deleteContact")];
                var removed = People.RemoveAll(p => p["resourceName"]!.GetValue<string>() == rn);
                return Task.FromResult(new GoogleHttpResponse(removed > 0 ? 200 : 404, "{}"));
            }
            return Task.FromResult(new GoogleHttpResponse(404, "{}"));
        }

        public GoogleHttpResponse Store(GoogleHttpRequest request)
        {
            var person = JsonNode.Parse(request.JsonBody!)!.AsObject();
            person["resourceName"] = $"people/c{next++}";
            People.Add((JsonObject)person.DeepClone());
            return Json(200, person);
        }

        static GoogleHttpResponse Json(int status, JsonObject body) => new(status, body.ToJsonString());
    }

    static JsonObject Person(string resourceName, string phone, string? crm = null)
    {
        var p = new JsonObject
        {
            ["resourceName"] = resourceName,
            ["phoneNumbers"] = new JsonArray(new JsonObject { ["value"] = phone }),
        };
        if (crm is not null)
            p["userDefined"] = new JsonArray(new JsonObject { ["key"] = GooglePeopleContactsService.CrmKeyField, ["value"] = crm });
        return p;
    }

    internal sealed record Rig(GooglePeopleContactsService Service, FakeGoogle Google, FakeSecrets Secrets, FakeLedgerStore Ledger, FakeTime Time, FakeBrowser Browser, FakeSettings Settings);

    internal static Rig Make(bool enabled = true, bool connected = true, bool freshAccess = true, Func<string, AuthorizationCallback>? callback = null, FakeLedgerStore? sharedLedger = null, IContactLedgerStore? ledgerStore = null)
    {
        var settings = new FakeSettings { GoogleContactsEnabled = enabled, GoogleContactsClientId = enabled ? "test-client.apps.googleusercontent.com" : "" };
        var secrets = new FakeSecrets();
        if (connected) secrets.Set(GoogleOAuthClient.RefreshTokenKey, "refresh-secret");
        var google = new FakeGoogle();
        var ledger = sharedLedger ?? new FakeLedgerStore();
        var time = new FakeTime(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        var browser = new FakeBrowser();
        var receiver = new FakeReceiver(callback ?? (state => new AuthorizationCallback("auth-code", state, null)));
        var oauth = new GoogleOAuthClient(settings, secrets, google, time, receiver, browser);
        if (connected && freshAccess) oauth.SeedAccessToken("cached-access", time.Now.AddMinutes(30));
        var service = new GooglePeopleContactsService(settings, oauth, google, ledgerStore ?? ledger, time);
        return new Rig(service, google, secrets, ledger, time, browser, settings);
    }

    static ContactContext Context(string number = Number, string source = "hubspot", CrmIdentity? crm = null, string name = "Jan Testovací", string? company = "Firma Test s.r.o.",
        string? sourceUrl = "https://app-eu1.hubspot.com/contacts/1/record/0-1/2") =>
        new(number, name, company, source, crm, sourceUrl);

    public static async Task Run(Action<string, bool> check)
    {
        // Disabled by default and nothing happens on the network.
        var off = Make(enabled: false);
        var offDraft = await off.Service.PrepareDraftAsync(Context(), default);
        check("google: disabled until configured", offDraft.Status == DraftStatus.Disabled && off.Google.Requests.Count == 0);
        check("google: default settings are off", !new FakeSettings().GoogleContactsEnabled);

        // Manual number without CRM/page context is never saved.
        var manual = Make();
        var manualDraft = await manual.Service.PrepareDraftAsync(Context(source: "manual"), default);
        check("google: manual number without context refused", manualDraft.Status == DraftStatus.MissingContext && manual.Google.Requests.Count == 0);
        var badNumber = await manual.Service.PrepareDraftAsync(Context(number: "abc"), default);
        check("google: non E.164 number refused", badNumber.Status == DraftStatus.InvalidNumber);

        // New contact: only a draft, no write until explicit confirm.
        var fresh = Make();
        var draft = await fresh.Service.PrepareDraftAsync(Context(crm: new CrmIdentity("hubspot", "1", "contact", "2")), default);
        check("google: new number yields draft", draft.Status == DraftStatus.ReadyToCreate && draft.Draft is not null);
        check("google: draft uses agreed name format", draft.Draft?.DisplayName == "Jan Testovací (Firma Test s.r.o.)");
        check("google: draft uses agreed group", draft.Draft?.GroupName == "base.com klienti");
        check("google: draft number is E.164", draft.Draft?.E164Number == E164);
        check("google: draft does not write", fresh.Google.Count("POST", "people:createContact") == 0 && fresh.Google.Count("POST", "/contactGroups") == 0);
        check("google: search warm-up sent first", fresh.Google.Requests.Count(r => r.Url.Contains("people:searchContacts")) >= 2
            && fresh.Google.Requests.First(r => r.Url.Contains("people:searchContacts")).Url.Contains("query=&"));
        var created = await fresh.Service.ConfirmCreateAsync(draft.Draft!, default);
        check("google: confirm creates once", created.Status == SaveStatus.Created && fresh.Google.Count("POST", "people:createContact") == 1);
        var body = JsonNode.Parse(fresh.Google.Requests.Last(r => r.Url.Contains("people:createContact")).JsonBody!)!;
        check("google: create body has group membership", body["memberships"]?[0]?["contactGroupMembership"]?["contactGroupResourceName"]?.GetValue<string>() == "contactGroups/g1");
        check("google: create body has company and number", body["organizations"]?[0]?["name"]?.GetValue<string>() == "Firma Test s.r.o." && body["phoneNumbers"]?[0]?["value"]?.GetValue<string>() == E164);
        check("google: ledger stores hash not raw number", fresh.Ledger.Entries.Count == 1 && !fresh.Ledger.Entries[0].Key.Contains("420000000101"));
        check("google: access token never in body", !fresh.Google.Requests.Any(r => (r.JsonBody ?? "").Contains("cached-access")));

        // Repeated dial / double confirm does not create twice.
        var again = await fresh.Service.PrepareDraftAsync(Context(crm: new CrmIdentity("hubspot", "1", "contact", "2")), default);
        check("google: repeated dial reports own contact", again.Status == DraftStatus.AlreadyCreatedByApp && again.Matches.Single().ResourceName == created.ResourceName);
        var doubleConfirm = await fresh.Service.ConfirmCreateAsync(draft.Draft!, default);
        check("google: double confirm does not create twice", doubleConfirm.Status == SaveStatus.AlreadyCreated && fresh.Google.Count("POST", "people:createContact") == 1);

        // Missing group is created only on confirm.
        var noGroup = Make();
        noGroup.Google.Groups.Clear();
        var ngDraft = await noGroup.Service.PrepareDraftAsync(Context(), default);
        await noGroup.Service.ConfirmCreateAsync(ngDraft.Draft!, default);
        check("google: missing group created on confirm", noGroup.Google.Count("POST", "/contactGroups") == 1 && noGroup.Google.Groups.Any(g => g["name"]!.GetValue<string>() == "base.com klienti"));

        // Single existing match → no write.
        var single = Make();
        single.Google.People.Add(Person("people/existing", "+420 000 000 101"));
        var singleDraft = await single.Service.PrepareDraftAsync(Context(), default);
        check("google: single match reported, no draft", singleDraft.Status == DraftStatus.ExistingMatch && singleDraft.Matches.Count == 1 && singleDraft.Draft is null);
        check("google: single match does not write", single.Google.Count("POST", "people:createContact") == 0);

        // Multiple matches → user chooses, never merged.
        var multi = Make();
        multi.Google.People.Add(Person("people/a", "+420000000101"));
        multi.Google.People.Add(Person("people/b", "+420 000 000 101"));
        multi.Google.People.Add(Person("people/other", "+420000000999"));
        var multiDraft = await multi.Service.PrepareDraftAsync(Context(), default);
        check("google: multiple matches need choice", multiDraft.Status == DraftStatus.MultipleMatches && multiDraft.Matches.Count == 2);
        check("google: multiple matches never written", multi.Google.Requests.All(r => r.Method == "GET"));

        // CRM identity disambiguates multiple phone matches.
        var crm = Make();
        crm.Google.People.Add(Person("people/a", "+420000000101", "hubspot:1/contact/7"));
        crm.Google.People.Add(Person("people/b", "+420000000101", "hubspot:1/contact/2"));
        var crmDraft = await crm.Service.PrepareDraftAsync(Context(crm: new CrmIdentity("hubspot", "1", "contact", "2")), default);
        check("google: CRM identity picks single match", crmDraft.Status == DraftStatus.ExistingMatch && crmDraft.Matches.Single().ResourceName == "people/b");

        // Expired access token: refresh fails → reconnect required, refresh token dropped, no write, no browser.
        var expired = Make(freshAccess: false);
        expired.Google.TokenHandler = _ => new GoogleHttpResponse(400, "{\"error\":\"invalid_grant\"}");
        var expiredDraft = await expired.Service.PrepareDraftAsync(Context(), default);
        check("google: refresh failure requires reconnect", expiredDraft.Status == DraftStatus.ReconnectRequired);
        check("google: failed refresh clears stored token", expired.Secrets.Get(GoogleOAuthClient.RefreshTokenKey) is null);
        check("google: reconnect is never automatic", expired.Browser.Opened.Count == 0 && expired.Google.Count("POST", "people:createContact") == 0);

        // Expired access token: refresh succeeds → continue.
        var refreshed = Make(freshAccess: false);
        var refreshedDraft = await refreshed.Service.PrepareDraftAsync(Context(), default);
        check("google: expired token refreshed once", refreshedDraft.Status == DraftStatus.ReadyToCreate && refreshed.Google.Count("POST", "oauth2.googleapis.com/token") == 1);
        var tokenForm = refreshed.Google.Requests.First(r => r.Url.Contains("oauth2")).Form!;
        check("google: refresh uses refresh_token grant", tokenForm["grant_type"] == "refresh_token" && tokenForm["refresh_token"] == "refresh-secret");

        // Not connected at all → reconnect required without network.
        var notConnected = Make(connected: false);
        var ncDraft = await notConnected.Service.PrepareDraftAsync(Context(), default);
        check("google: not connected requires connect", ncDraft.Status == DraftStatus.ReconnectRequired && notConnected.Browser.Opened.Count == 0);

        // 401 on create → refresh once and retry once (401 = not processed).
        var unauth = Make();
        var uDraft = await unauth.Service.PrepareDraftAsync(Context(), default);
        unauth.Google.CreateScript.Enqueue(_ => new GoogleHttpResponse(401, "{}"));
        var uSaved = await unauth.Service.ConfirmCreateAsync(uDraft.Draft!, default);
        check("google: 401 then refresh creates exactly one", uSaved.Status == SaveStatus.Created && unauth.Google.People.Count == 1 && unauth.Google.Count("POST", "oauth2.googleapis.com/token") == 1);

        // 401 and refresh fails → reconnect, nothing pending.
        var unauthFail = Make();
        var ufDraft = await unauthFail.Service.PrepareDraftAsync(Context(), default);
        unauthFail.Google.CreateScript.Enqueue(_ => new GoogleHttpResponse(401, "{}"));
        unauthFail.Google.TokenHandler = _ => new GoogleHttpResponse(400, "{\"error\":\"invalid_grant\"}");
        var ufSaved = await unauthFail.Service.ConfirmCreateAsync(ufDraft.Draft!, default);
        check("google: 401 with failed refresh needs reconnect", ufSaved.Status == SaveStatus.ReconnectRequired && unauthFail.Ledger.Entries.Count == 0 && unauthFail.Google.Count("POST", "people:createContact") == 1);

        // 429 → no automatic retry, nothing pending.
        var limited = Make();
        var lDraft = await limited.Service.PrepareDraftAsync(Context(), default);
        limited.Google.CreateScript.Enqueue(_ => new GoogleHttpResponse(429, "{}"));
        var lSaved = await limited.Service.ConfirmCreateAsync(lDraft.Draft!, default);
        check("google: 429 is not retried", lSaved.Status == SaveStatus.RateLimited && limited.Google.Count("POST", "people:createContact") == 1 && limited.Ledger.Entries.Count == 0);

        // Timeout after the server committed → uncertain; next confirm reconciles instead of a second POST.
        var timeout = Make();
        var tDraft = await timeout.Service.PrepareDraftAsync(Context(), default);
        timeout.Google.CreateScript.Enqueue(r => { timeout.Google.Store(r); throw new TimeoutException("simulated"); });
        var tSaved = await timeout.Service.ConfirmCreateAsync(tDraft.Draft!, default);
        check("google: timeout is uncertain", tSaved.Status == SaveStatus.Uncertain && timeout.Ledger.Entries.Single().State == LedgerState.Pending
            && tSaved.PendingKey == tDraft.Draft!.IdentityKey);
        var tRetry = await timeout.Service.ConfirmCreateAsync(tDraft.Draft!, default);
        check("google: retry after timeout reconciles", tRetry.Status == SaveStatus.Created && timeout.Google.Count("POST", "people:createContact") == 1 && timeout.Google.People.Count == 1);
        var tRedial = await timeout.Service.PrepareDraftAsync(Context(), default);
        check("google: redial after reconcile does not draft again", tRedial.Status == DraftStatus.AlreadyCreatedByApp);

        // Timeout before commit → still uncertain, still no blind second POST, release is explicit.
        var lost = Make();
        var loDraft = await lost.Service.PrepareDraftAsync(Context(), default);
        lost.Google.CreateScript.Enqueue(_ => throw new TimeoutException("simulated"));
        await lost.Service.ConfirmCreateAsync(loDraft.Draft!, default);
        var loRetry = await lost.Service.ConfirmCreateAsync(loDraft.Draft!, default);
        check("google: unresolved timeout never re-POSTs", loRetry.Status == SaveStatus.Uncertain && lost.Google.Count("POST", "people:createContact") == 1);
        var loRedial = await lost.Service.PrepareDraftAsync(Context(), default);
        check("google: redial while uncertain blocks new draft", loRedial.Status == DraftStatus.Uncertain && loRedial.Draft is null);
        check("google: uncertain draft result carries pending key", loRedial.PendingKey == loDraft.Draft!.IdentityKey);
        lost.Service.ReleaseUncertain(loRedial.PendingKey!);
        var loAfter = await lost.Service.ConfirmCreateAsync(loDraft.Draft!, default);
        check("google: explicit release allows one new create", loAfter.Status == SaveStatus.Created && lost.Google.Count("POST", "people:createContact") == 2 && lost.Google.People.Count == 1);

        // Undo: own contact deleted, foreign contact refused.
        var undo = Make();
        undo.Google.People.Add(Person("people/foreign", "+420000000555"));
        var unDraft = await undo.Service.PrepareDraftAsync(Context(), default);
        var unSaved = await undo.Service.ConfirmCreateAsync(unDraft.Draft!, default);
        var foreign = await undo.Service.UndoAsync("people/foreign", default);
        check("google: undo refuses foreign contact", foreign.Status == UndoStatus.NotOwned && undo.Google.Count("DELETE", "") == 0 && undo.Google.People.Count == 2);
        var own = await undo.Service.UndoAsync(unSaved.ResourceName!, default);
        check("google: undo deletes own contact", own.Status == UndoStatus.Deleted && undo.Google.People.Count == 1 && undo.Ledger.Entries.Count == 0);
        var twice = await undo.Service.UndoAsync(unSaved.ResourceName!, default);
        check("google: undo twice is refused", twice.Status == UndoStatus.NotOwned && undo.Google.Count("DELETE", "") == 1);

        // OAuth: PKCE S256 (RFC 7636 appendix B vector) and explicit connect only.
        check("google: PKCE S256 challenge", GoogleOAuthClient.CreateCodeChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk") == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
        var verifier = GoogleOAuthClient.CreateCodeVerifier();
        check("google: PKCE verifier length", verifier.Length is >= 43 and <= 128 && verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'));
        var connect = Make(connected: false);
        connect.Google.TokenHandler = _ => new GoogleHttpResponse(200, "{\"access_token\":\"a\",\"refresh_token\":\"r\",\"expires_in\":3600}");
        var connected = await connect.Service.Auth.ConnectAsync(default);
        var authUrl = connect.Browser.Opened.Single().AbsoluteUri;
        check("google: connect opens consent with PKCE", authUrl.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?") && authUrl.Contains("code_challenge_method=S256") && authUrl.Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A49152%2F"));
        check("google: connect requests contacts scope", authUrl.Contains(Uri.EscapeDataString("https://www.googleapis.com/auth/contacts")));
        var exchange = connect.Google.Requests.Single(r => r.Url.Contains("oauth2")).Form!;
        check("google: code exchange sends verifier", exchange["grant_type"] == "authorization_code" && exchange["code_verifier"].Length >= 43 && exchange["code"] == "auth-code");
        check("google: connect result", connected.Status == ConnectStatus.Connected);
        var badState = Make(connected: false, callback: _ => new AuthorizationCallback("auth-code", "forged", null));
        badState.Google.TokenHandler = _ => new GoogleHttpResponse(200, "{\"access_token\":\"a\",\"refresh_token\":\"r\",\"expires_in\":3600}");
        var forged = await badState.Service.Auth.ConnectAsync(default);
        check("google: state mismatch rejected", forged.Status == ConnectStatus.Failed && badState.Secrets.Values.Count == 0 && !badState.Google.Requests.Any(r => r.Url.Contains("oauth2")));
        var disabledConnect = await Make(enabled: false, connected: false).Service.Auth.ConnectAsync(default);
        check("google: connect needs client id", disabledConnect.Status == ConnectStatus.NotConfigured);
        await connect.Service.Auth.DisconnectAsync(default);
        check("google: disconnect clears tokens", connect.Secrets.Values.Count == 0 && !connect.Service.Auth.IsConnected);

        await ReviewFindingChecks(check);
    }

    /// <summary>Regression checks for the 2026-12-02 review findings.</summary>
    static async Task ReviewFindingChecks(Action<string, bool> check)
    {
        var crmA = new CrmIdentity("hubspot", "1", "contact", "2");

        // R1: release applies only to the identity that is uncertain, never to another pending one.
        var two = Make();
        var aDraft = (await two.Service.PrepareDraftAsync(Context(), default)).Draft!;
        two.Google.CreateScript.Enqueue(_ => throw new TimeoutException("simulated"));
        await two.Service.ConfirmCreateAsync(aDraft, default);
        var bDraft = (await two.Service.PrepareDraftAsync(Context(number: "+420 000 000 102", name: "Eva Testovací"), default)).Draft!;
        two.Google.CreateScript.Enqueue(r => { two.Google.Store(r); throw new TimeoutException("simulated"); });
        await two.Service.ConfirmCreateAsync(bDraft, default);
        two.Google.People.Clear(); // index lag: B is committed but not searchable yet
        var aAgain = await two.Service.PrepareDraftAsync(Context(), default);
        check("google: uncertain result names its own identity", aAgain.Status == DraftStatus.Uncertain && aAgain.PendingKey == aDraft.IdentityKey);
        two.Service.ReleaseUncertain(aAgain.PendingKey!);
        check("google: releasing one pending keeps the other", two.Ledger.Entries.Count == 1 && two.Ledger.Entries[0].Key == bDraft.IdentityKey && two.Ledger.Entries[0].State == LedgerState.Pending);

        // R2: after a restart (fresh service on the same ledger) the pending entry can still be released explicitly.
        var before = Make();
        var rDraft = (await before.Service.PrepareDraftAsync(Context(), default)).Draft!;
        before.Google.CreateScript.Enqueue(_ => throw new TimeoutException("simulated"));
        await before.Service.ConfirmCreateAsync(rDraft, default);
        var after = Make(sharedLedger: before.Ledger);
        var stuck = await after.Service.PrepareDraftAsync(Context(), default);
        check("google: pending survives restart with release key", stuck.Status == DraftStatus.Uncertain && stuck.PendingKey == rDraft.IdentityKey);
        after.Service.ReleaseUncertain(stuck.PendingKey!);
        var freed = await after.Service.PrepareDraftAsync(Context(), default);
        check("google: release after restart allows a new draft", freed.Status == DraftStatus.ReadyToCreate && before.Ledger.Entries.Count == 0);

        // R3: a number without an explicit international prefix is never guessed from the Windows region.
        var national = Make();
        var nat = await national.Service.PrepareDraftAsync(Context(number: "000000101"), default);
        check("google: national-format number refused", nat.Status == DraftStatus.InvalidNumber && national.Google.Requests.Count == 0);
        var intl00 = await national.Service.PrepareDraftAsync(Context(number: "00420 000 000 101"), default);
        check("google: 00 prefix accepted as international", intl00.Status == DraftStatus.ReadyToCreate && intl00.Draft?.E164Number == E164);
        var tooShort = await national.Service.PrepareDraftAsync(Context(number: "+420 000 01"), default);
        check("google: impossible number length refused", tooShort.Status == DraftStatus.InvalidNumber);

        // R4/R11: 401 on create then the forced refresh fails at the token endpoint → nothing pending, not uncertain.
        var refresh5xx = Make();
        var r5Draft = (await refresh5xx.Service.PrepareDraftAsync(Context(), default)).Draft!;
        refresh5xx.Google.CreateScript.Enqueue(_ => new GoogleHttpResponse(401, "{}"));
        refresh5xx.Google.TokenHandler = _ => new GoogleHttpResponse(503, "{}");
        var r5 = await refresh5xx.Service.ConfirmCreateAsync(r5Draft, default);
        check("google: 401 then token 5xx is failed, not pending", r5.Status == SaveStatus.Failed && refresh5xx.Ledger.Entries.Count == 0
            && refresh5xx.Google.Count("POST", "people:createContact") == 1);
        // Expired token whose refresh times out before anything is sent → no Pending entry, no create.
        var tokenDown = Make();
        var tdDraft = (await tokenDown.Service.PrepareDraftAsync(Context(), default)).Draft!;
        tokenDown.Time.Now = tokenDown.Time.Now.AddHours(2);
        tokenDown.Google.TokenHandler = _ => throw new TimeoutException("simulated");
        var td = await tokenDown.Service.ConfirmCreateAsync(tdDraft, default);
        check("google: token failure before create leaves nothing pending", td.Status == SaveStatus.Failed && tokenDown.Ledger.Entries.Count == 0
            && tokenDown.Google.Count("POST", "people:createContact") == 0);

        // R6: a throwing browser launcher stops the loopback wait and reports failure.
        var receiver = new WaitingReceiver();
        var settings = new FakeSettings { GoogleContactsEnabled = true, GoogleContactsClientId = "test-client.apps.googleusercontent.com" };
        var oauth = new GoogleOAuthClient(settings, new FakeSecrets(), new FakeGoogle(), TimeProvider.System, receiver, new ThrowingBrowser());
        ConnectResult? thrown = null;
        try { thrown = await oauth.ConnectAsync(default); } catch (Exception) { }
        check("google: browser exception fails connect and stops listener", thrown?.Status == ConnectStatus.Failed && thrown.Code == "BROWSER" && receiver.Token.IsCancellationRequested);

        // R7: ledger I/O failure maps to a result and never proceeds to create.
        var ioRig = Make();
        var ioDraft = (await ioRig.Service.PrepareDraftAsync(Context(), default)).Draft!;
        ioRig.Ledger.Fault = new IOException("locked");
        DraftResult? ioPrep = null; SaveResult? ioSave = null;
        try { ioPrep = await ioRig.Service.PrepareDraftAsync(Context(), default); } catch (Exception) { }
        try { ioSave = await ioRig.Service.ConfirmCreateAsync(ioDraft, default); } catch (Exception) { }
        check("google: ledger I/O failure on draft is unavailable", ioPrep?.Status == DraftStatus.Unavailable && ioPrep.Code == "LEDGER");
        check("google: ledger I/O failure on confirm never creates", ioSave?.Status == SaveStatus.Failed && ioRig.Google.Count("POST", "people:createContact") == 0);

        // R8: untrusted CRM/page fields with control or bidi characters or excessive length are refused.
        var inject = Make();
        var nl = await inject.Service.PrepareDraftAsync(Context(name: "Jan\nČíslo: +420 000 000 999\nX"), default);
        var bidi = await inject.Service.PrepareDraftAsync(Context(company: "ACME‮"), default);
        var longName = await inject.Service.PrepareDraftAsync(Context(name: new string('a', 101)), default);
        var badCrm = await inject.Service.PrepareDraftAsync(Context(crm: new CrmIdentity("hubspot", "1", "contact", "2\n3")), default);
        check("google: name with newline refused", nl.Status == DraftStatus.InvalidContext);
        check("google: bidi override refused", bidi.Status == DraftStatus.InvalidContext);
        check("google: over-long name refused", longName.Status == DraftStatus.InvalidContext);
        check("google: CRM identity with control char refused", badCrm.Status == DraftStatus.InvalidContext && inject.Google.Requests.Count == 0);

        // R9: source URL is stored without query and fragment (tokens must not reach Google Contacts).
        var url = Make();
        var uDraft = (await url.Service.PrepareDraftAsync(Context(crm: crmA, sourceUrl: "https://app.hubspot.com/contacts/1/record/0-1/2?token=SECRET#x"), default)).Draft!;
        check("google: source URL query and fragment removed", uDraft.SourceUrl == "https://app.hubspot.com/contacts/1/record/0-1/2");
        await url.Service.ConfirmCreateAsync(uDraft, default);
        check("google: create body has no URL secrets", !url.Google.Requests.Any(r => (r.JsonBody ?? "").Contains("SECRET")));

        // R10: the same number from another source / without CRM identity never creates a second contact (index lag).
        var lag = Make();
        var withCrm = (await lag.Service.PrepareDraftAsync(Context(crm: crmA), default)).Draft!;
        var noCrm = (await lag.Service.PrepareDraftAsync(Context(source: "compass"), default)).Draft!;
        await lag.Service.ConfirmCreateAsync(withCrm, default);
        lag.Google.People.Clear();
        var redialNoCrm = await lag.Service.PrepareDraftAsync(Context(source: "compass"), default);
        check("google: same number without CRM after create is known", redialNoCrm.Status == DraftStatus.AlreadyCreatedByApp);
        var redialOtherCrm = await lag.Service.PrepareDraftAsync(Context(crm: new CrmIdentity("hubspot", "1", "contact", "9")), default);
        check("google: same number other CRM after create is known", redialOtherCrm.Status == DraftStatus.AlreadyCreatedByApp);
        var secondSave = await lag.Service.ConfirmCreateAsync(noCrm, default);
        check("google: stale draft for same number does not POST again", secondSave.Status == SaveStatus.AlreadyCreated && lag.Google.Count("POST", "people:createContact") == 1);

        // R12: client secret is stored only on the explicit connect action.
        var secretRig = Make(connected: false);
        secretRig.Google.TokenHandler = _ => new GoogleHttpResponse(200, "{\"access_token\":\"a\",\"refresh_token\":\"r\",\"expires_in\":3600}");
        await secretRig.Service.Auth.ConnectAsync(default, "client-secret-value");
        var exch = secretRig.Google.Requests.Single(r => r.Url.Contains("oauth2.googleapis.com/token")).Form!;
        check("google: connect stores and sends client secret", secretRig.Secrets.Get(GoogleOAuthClient.ClientSecretKey) == "client-secret-value" && exch["client_secret"] == "client-secret-value");

        // R14: disconnect revokes the refresh token once (best effort) and always clears local copies.
        var revoke = Make();
        await revoke.Service.Auth.DisconnectAsync(default);
        var revokeReq = revoke.Google.Requests.Where(r => r.Url.StartsWith("https://oauth2.googleapis.com/revoke")).ToList();
        check("google: disconnect revokes refresh token once", revokeReq.Count == 1 && revokeReq[0].Form?["token"] == "refresh-secret" && revoke.Secrets.Values.Count == 0);
        var revokeDown = Make();
        revokeDown.Google.RevokeHandler = _ => throw new TimeoutException("simulated");
        var revokeFailed = true;
        try { await revokeDown.Service.Auth.DisconnectAsync(default); revokeFailed = false; } catch (Exception) { }
        check("google: failed revoke still clears local tokens", !revokeFailed && revokeDown.Secrets.Values.Count == 0
            && revokeDown.Google.Requests.Count(r => r.Url.Contains("/revoke")) == 1);
    }
}
