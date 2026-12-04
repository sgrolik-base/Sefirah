// Integration review fixes (feat/sales-integrations): F08 dial context -> F10/F12, Google ledger corruption,
// outbox recovery + HubSpot sink, retention of rejected writes. Synthetic data only (+420 000 000 xxx, fake portals/tokens);
// fake HTTP layers stand in for HubSpot and Google, no network, CRM or contacts are touched.
using Sefirah.Data.Models;
using Sefirah.Services;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.GoogleContacts;
using Sefirah.Services.Integrations.HubSpot;
using Sefirah.Utils;
using DialContext = Sefirah.Services.ContactContext;
using GoogleContext = Sefirah.Services.Integrations.GoogleContacts.ContactContext;
using DialCrm = Sefirah.Data.Models.CrmIdentity;
using Rig = HubSpotWritebackChecks.Rig;

static class IntegrationReviewChecks
{
    private const string Portal = "0000000";
    private static readonly DateTimeOffset LinkNow = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static string Link(string number = "%2B420000000101", string extra = "&portal=0000000&type=0-1&oid=987654321&name=Jan%20Test") =>
        $"sefirah:dial?v=1&id=req-0001-abcd&n={number}&src=hubspot&ts=1800000000&exp=1800000120{extra}";

    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-integration-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await DialContextToDrafts(check);
            await LedgerCorruption(dir, check);
            await OutboxRecoveryWithHubSpot(dir, check);
            await RetentionOfRejected(dir, check);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task DialContextToDrafts(Action<string, bool> check)
    {
        var parsed = DialRequestParser.Parse(Link(), LinkNow).Request!;
        var store = new ContactContextStore(new ManualClock());
        var remembered = store.Remember(parsed);

        // F12: the parsed DialRequest reaches a Google draft (name from the link, CRM identity normalised).
        var google = DialContextAdapter.ToGoogleContact(remembered);
        check("f08->f12: dial context maps to a Google contact context", google is { Number: "+420000000101", Name: "Jan Test", Source: "hubspot", Company: null }
            && google.Crm is { System: "hubspot", PortalId: Portal, ObjectType: "contact", ObjectId: "987654321" });
        var rig = GoogleContactsChecks.Make();
        var draft = await rig.Service.PrepareDraftAsync(google!, default);
        check("f08->f12: mapped context yields a Google draft, nothing written", draft.Status == DraftStatus.ReadyToCreate
            && draft.Draft?.Crm?.Key == "hubspot:0000000/contact/987654321" && rig.Google.Count("POST", "people:createContact") == 0);
        var nameless = DialContextAdapter.ToGoogleContact(store.Remember(DialRequestParser.Parse(Link(number: "%2B420000000102", extra: "&portal=0000000&type=0-1&oid=1"), LinkNow).Request!));
        check("f08->f12: link without a name offers no Google save", nameless is null);
        var tel = DialRequestParser.Parse("sefirah:dial?v=1&id=req-0002-abcd&n=%2B420000000103&src=tel&ts=1800000000&exp=1800000120&name=X", LinkNow).Request!;
        check("f08->f12: tel link (no CRM source) offers no Google save", DialContextAdapter.ToGoogleContact(store.Remember(tel)) is null);
        check("f08->f12: no context, no Google save", DialContextAdapter.ToGoogleContact(null) is null);
        var lusha = DialRequestParser.Parse("sefirah:dial?v=1&id=req-0003-abcd&n=%2B420000000104&src=lusha&ts=1800000000&exp=1800000120&name=Jana%20Test", LinkNow).Request!;
        check("f14: Lusha/Apollo page context offers no Google save (not mapped)", DialContextAdapter.ToGoogleContact(new ContactContextStore(new ManualClock()).Remember(lusha)) is null);

        // F10: the CRM record of the link is only a candidate after a read-only check in the configured portal.
        var found = store.FindByNumber("+420 000 000 101");
        check("f08->f10: lookup by number does not change the dialer's current context", found.Count == 1 && store.Current?.RequestId == tel.RequestId);
        var record = DialContextAdapter.HubSpotRecordFor(found);
        check("f08->f10: HubSpot identity from the link", record is { PortalId: Portal, Type: CrmObjectType.Contact, ObjectId: "987654321" });

        var http = new RecordHttp();
        http.Records["/crm/v3/objects/contacts/987654321"] = """{"id":"987654321","properties":{"firstname":"Jana","lastname":"Ověřená","company":"Firma Test"}}""";
        var lookup = new HubSpotContactLookup(http, new HubSpotWritebackChecks.FakeCredentials { Value = new HubSpotCredential(Portal, "fake-token") });
        var verified = await lookup.GetRecordAsync(record!.Value.PortalId, record.Value.Type, record.Value.ObjectId, default);
        check("f08->f10: record verified read-only, name taken from HubSpot not from the link", verified is { ObjectId: "987654321", DisplayName: "Jana Ověřená (Firma Test)" }
            && http.Requests.All(r => r.Method == HttpMethod.Get));
        check("f08->f10: other portal is never looked up", await lookup.GetRecordAsync("2222222", CrmObjectType.Contact, "987654321", default) is null && http.Requests.Count == 1);
        check("f08->f10: missing record (404) is not a candidate", await lookup.GetRecordAsync(Portal, CrmObjectType.Contact, "555", default) is null);

        var ev = CallEvent.Create("devA", 1, "+420 000 000 101", true, "Outgoing", 1_800_000_000_000, 30);
        var phoneMatch = new CrmTarget(Portal, CrmObjectType.Contact, "987654321", "Jana Ověřená (Firma Test)");
        var other = new CrmTarget(Portal, CrmObjectType.Contact, "111", "Jiný Kontakt");
        var callDraft = DialContextAdapter.CreateDraft(ev, [phoneMatch, other], verified);
        check("f08->f10: verified link record is the preselected dial context, not duplicated", callDraft.DialContext == verified && callDraft.SelectedTarget == verified
            && callDraft.Candidates.Count == 2 && callDraft.Outcome is null);
        check("f08->f10: without a verified record the draft uses phone matches only", DialContextAdapter.CreateDraft(ev, [phoneMatch, other], null) is { DialContext: null, SelectedTarget: null, RequiresTargetChoice: true });

        var twoRecords = new List<DialContext> { remembered, remembered with { RequestId = "req-0003-abcd", Crm = new DialCrm(Portal, "0-1", "222") } };
        check("f08->f10: several CRM records for one number preselect nothing", DialContextAdapter.HubSpotRecordFor(twoRecords) is null);
        check("f08->f10: Compass context is not a HubSpot record", DialContextAdapter.HubSpotRecordFor([remembered with { Source = DialSource.Compass, Crm = new DialCrm(null, "client", "4521") }]) is null);
    }

    private static async Task LedgerCorruption(string dir, Action<string, bool> check)
    {
        var path = Path.Combine(dir, "google-contacts-ledger.json");
        await File.WriteAllTextAsync(path, "[{\"Key\":\"trunc");
        var file = new JsonContactLedgerFile(path);
        Exception? error = null;
        try { file.Load(); } catch (Exception ex) { error = ex; }
        var backups = Directory.GetFiles(dir, "google-contacts-ledger.json.*.bad");
        check("google ledger: corrupt file throws an I/O error instead of returning empty", error is IOException);
        check("google ledger: corrupt file is kept as .bad copy and not overwritten", backups.Length == 1
            && await File.ReadAllTextAsync(path) == "[{\"Key\":\"trunc" && await File.ReadAllTextAsync(backups[0]) == "[{\"Key\":\"trunc");

        var rig = GoogleContactsChecks.Make(ledgerStore: file);
        var context = new GoogleContext("+420 000 000 102", "Jan Test", null, "hubspot");
        var prepared = await rig.Service.PrepareDraftAsync(context, default);
        check("google ledger: corrupt ledger blocks the draft", prepared is { Status: DraftStatus.Unavailable, Code: "LEDGER" });
        var draft = new ContactDraft("draft-1", "key-1", "+420000000102", "Jan Test", null, GooglePeopleContactsService.GroupName, "hubspot", null, null);
        var saved = await rig.Service.ConfirmCreateAsync(draft, default);
        check("google ledger: corrupt ledger never creates a contact", saved.Status == SaveStatus.Failed && rig.Google.Count("POST", "people:createContact") == 0
            && await File.ReadAllTextAsync(path) == "[{\"Key\":\"trunc");

        var okPath = Path.Combine(dir, "ok-ledger.json");
        var ok = new JsonContactLedgerFile(okPath);
        ok.Save([new ContactLedgerEntry("k", "d", LedgerState.Pending, null, DateTimeOffset.UnixEpoch)]);
        check("google ledger: valid file round-trips", new JsonContactLedgerFile(okPath).Load() is [{ Key: "k", State: LedgerState.Pending }]);
    }

    private static async Task OutboxRecoveryWithHubSpot(string dir, Action<string, bool> check)
    {
        // Outbox file corrupted once: later confirmed calls must still be written in the same confirm.
        var folder = Path.Combine(dir, "recovered");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "outbox.json"), "{ not json");
        var rig = Rig.Create(dir, "recovered");
        var ev = CallEvent.Create("devA", 7, "+420 000 000 401", true, "Outgoing", 1_800_000_000_000, 40);
        var draft = CallWriteDraft.Create(ev, [new CrmTarget(Portal, CrmObjectType.Contact, "101", "Jan Test")]);
        draft.Outcome = CallBusinessOutcome.Talked;
        var state = await rig.Service.ConfirmAndSendAsync(draft, default);
        var posts = rig.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == HubSpotCallSink.CallsPath);
        check("outbox recovered + HubSpot: confirmed call is written in one confirm", state == OutboxState.Done && posts == 1);
        var second = await rig.Service.ConfirmAndSendAsync(draft, default);
        check("outbox recovered + HubSpot: no duplicate POST", second == OutboxState.Done
            && rig.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == HubSpotCallSink.CallsPath) == 1);
    }

    private static async Task RetentionOfRejected(string dir, Action<string, bool> check)
    {
        var http = new HubSpotWritebackChecks.FakeHubSpot { NextCreate = HubSpotWritebackChecks.FakeHubSpot.CreateMode.Forbidden };
        var rig = Rig.Create(dir, "retention-failed", http);
        var ev = CallEvent.Create("devA", 8, "+420 000 000 402", true, "Outgoing", 1_800_000_000_000, 40);
        var draft = CallWriteDraft.Create(ev, [new CrmTarget(Portal, CrmObjectType.Contact, "101", "Jan Test")]);
        draft.Outcome = CallBusinessOutcome.NotReached;
        draft.Note = "Poznámka 402";
        var state = await rig.Service.ConfirmAndSendAsync(draft, default);
        rig.Clock.AdvanceWithoutTimers(TimeSpan.FromDays(400));
        await rig.Outbox.PurgeDoneAsync(30);
        rig.Service.PurgeConfirmations(30);
        var outboxText = await File.ReadAllTextAsync(Path.Combine(rig.Folder, "outbox.json"));
        var writesText = await File.ReadAllTextAsync(Path.Combine(rig.Folder, "call-writes.json"));
        check("retention: rejected (Failed) write older than retention is purged from the outbox", state == OutboxState.Failed
            && rig.Outbox.Snapshot().Count == 0 && !outboxText.Contains("000 000 402") && !outboxText.Contains("000000402"));
        check("retention: its unsent confirmation (number, note) is purged too", rig.Service.Get(ev.DurableKey) is null && !writesText.Contains("402"));

        // Unknown (uncertain create) is kept until reconciled, even past retention.
        var http2 = new HubSpotWritebackChecks.FakeHubSpot { NextCreate = HubSpotWritebackChecks.FakeHubSpot.CreateMode.CommitThenTimeout, SearchLagging = true };
        var rig2 = Rig.Create(dir, "retention-unknown", http2);
        var ev2 = CallEvent.Create("devA", 9, "+420 000 000 403", true, "Outgoing", 1_800_000_000_000, 40);
        var draft2 = CallWriteDraft.Create(ev2, [new CrmTarget(Portal, CrmObjectType.Contact, "101", "Jan Test")]);
        draft2.Outcome = CallBusinessOutcome.Talked;
        var state2 = await rig2.Service.ConfirmAndSendAsync(draft2, default);
        rig2.Clock.AdvanceWithoutTimers(TimeSpan.FromDays(400));
        await rig2.Outbox.PurgeDoneAsync(30);
        check("retention: uncertain (Unknown) write is kept until reconciled", state2 == OutboxState.Unknown && rig2.Outbox.Snapshot().Count == 1);
    }

    /// <summary>Read-only HubSpot record endpoint: GET /crm/v3/objects/{type}/{id} answers from <see cref="Records"/>, else 404.</summary>
    private sealed class RecordHttp : IHubSpotHttp
    {
        public Dictionary<string, string> Records { get; } = [];
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        public Task<HubSpotHttpResponse> SendAsync(HttpMethod method, string path, string? jsonBody, string accessToken, CancellationToken cancellationToken)
        {
            Requests.Add((method, path));
            var bare = path.Split('?')[0];
            return Task.FromResult(method == HttpMethod.Get && Records.TryGetValue(bare, out var body)
                ? new HubSpotHttpResponse(200, body)
                : new HubSpotHttpResponse(404, "{}"));
        }
    }
}
