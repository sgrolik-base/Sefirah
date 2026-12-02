// Synthetic data only (+420 000 000 xxx, fake portal 0000000, fake token). A fake HTTP layer stands in for HubSpot;
// no network, CRM or real account is touched.
using System.Text.Json;
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.HubSpot;

static class HubSpotWritebackChecks
{
    private const string Portal = "0000000";
    private const string Token = "fake-token-never-logged";

    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-hubspot-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            await RunIn(dir, check);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static CallEvent Ev(long id, long duration = 65) =>
        CallEvent.Create("devA", id, "+420 000 000 201", isOutgoing: true, technicalState: "Outgoing",
            timestampMillis: 1_800_000_000_000, durationSeconds: duration);

    private static CrmTarget Contact(string id, string name) => new(Portal, CrmObjectType.Contact, id, name);

    internal sealed class Rig
    {
        public required ManualClock Clock { get; init; }
        public required FakeHubSpot Http { get; init; }
        public required FakeCredentials Credentials { get; init; }
        public required CallWriteStore Store { get; init; }
        public required CallOutbox Outbox { get; init; }
        public required HubSpotCallSink Sink { get; init; }
        public required CallWriteService Service { get; init; }
        public required string Folder { get; init; }

        public static Rig Create(string dir, string name, FakeHubSpot? http = null, ManualClock? clock = null)
        {
            var folder = Path.Combine(dir, name);
            Directory.CreateDirectory(folder);
            clock ??= NewClock();
            http ??= new FakeHubSpot();
            var credentials = new FakeCredentials { Value = new HubSpotCredential(Portal, Token) };
            var store = new CallWriteStore(Path.Combine(folder, "call-writes.json"));
            var outbox = new CallOutbox(Path.Combine(folder, "outbox.json"), clock);
            var sink = new HubSpotCallSink(http, credentials, store, clock);
            return new Rig
            {
                Clock = clock, Http = http, Credentials = credentials, Store = store, Outbox = outbox, Sink = sink,
                Service = new CallWriteService(outbox, store, sink, clock), Folder = folder
            };
        }
    }

    internal static ManualClock NewClock()
    {
        var clock = new ManualClock();
        clock.AdvanceWithoutTimers(TimeSpan.FromDays(20_900));
        return clock;
    }

    private static CallWriteDraft ReadyDraft(CallEvent ev, string note = "Domluven další krok")
    {
        var draft = CallWriteDraft.Create(ev, [Contact("101", "Jan Test (Firma Test)")]);
        draft.Outcome = CallBusinessOutcome.Talked;
        draft.Note = note;
        return draft;
    }

    private static async Task RunIn(string dir, Action<string, bool> check)
    {
        // --- draft rules: human outcome, explicit target choice, nothing sent before confirm ---
        var longCall = Ev(1, duration: 120);
        var single = CallWriteDraft.Create(longCall, [Contact("101", "Jan Test")]);
        check("draft outcome is never derived from duration", single.Outcome is null && single.ValidationError is not null);
        check("single match is preselected", single.SelectedTarget?.ObjectId == "101" && !single.RequiresTargetChoice);
        check("draft without outcome cannot be confirmed", Throws(() => single.Confirm(DateTimeOffset.UnixEpoch)));

        var multi = CallWriteDraft.Create(longCall, [Contact("101", "Jan Test"), Contact("102", "Jana Test")]);
        multi.Outcome = CallBusinessOutcome.Talked;
        check("multiple contacts with same number require a pick", multi.RequiresTargetChoice && multi.SelectedTarget is null && multi.ValidationError is not null);
        check("multiple contacts: confirm refused until picked", Throws(() => multi.Confirm(DateTimeOffset.UnixEpoch)));
        multi.SelectedTarget = Contact("999", "Not offered");
        check("target outside candidates is refused", Throws(() => multi.Confirm(DateTimeOffset.UnixEpoch)));
        multi.SelectedTarget = multi.Candidates[1];
        var confirmedMulti = multi.Confirm(DateTimeOffset.UnixEpoch);
        check("picked contact is the association target", confirmedMulti.Target.ObjectId == "102");

        var none = CallWriteDraft.Create(longCall, []);
        none.Outcome = CallBusinessOutcome.NotReached;
        check("no matching contact cannot be confirmed", none.ValidationError is not null && Throws(() => none.Confirm(DateTimeOffset.UnixEpoch)));

        var context = CallWriteDraft.Create(longCall, [Contact("101", "A"), Contact("102", "B")], dialContext: new CrmTarget(Portal, CrmObjectType.Deal, "555", "Deal"));
        check("explicit dial context is preselected over phone matches", context.SelectedTarget?.ObjectType == CrmObjectType.Deal && !context.RequiresTargetChoice);

        // --- success: one POST with association, remote id persisted, Done ---
        var ok = Rig.Create(dir, "success");
        var okState = await ok.Service.ConfirmAndSendAsync(ReadyDraft(Ev(10)), default);
        var post = ok.Http.Requests.Single();
        using (var json = JsonDocument.Parse(post.Body!))
        {
            var props = json.RootElement.GetProperty("properties");
            var assoc = json.RootElement.GetProperty("associations")[0];
            check("success posts one call to the Calls API", post.Method == HttpMethod.Post && post.Path == "/crm/v3/objects/calls" && post.Token == Token);
            check("call properties carry direction and duration in ms", props.GetProperty("hs_call_direction").GetString() == "OUTBOUND" && props.GetProperty("hs_call_duration").GetString() == "65000");
            check("call body carries human outcome, note and marker", props.GetProperty("hs_call_body").GetString() is { } body
                && body.Contains("Mluvili jsme") && body.Contains("Domluven další krok") && body.Contains(HubSpotCallSink.MarkerFor(Ev(10).DurableKey)));
            check("association targets the chosen contact", assoc.GetProperty("to").GetProperty("id").GetString() == "101"
                && assoc.GetProperty("types")[0].GetProperty("associationTypeId").GetInt32() == 194);
            check("technical state is not sent as a call status", !props.TryGetProperty("hs_call_status", out _));
        }
        check("success persists remote id and is Done", okState == OutboxState.Done && ok.Store.Get(Ev(10).DurableKey)?.RemoteCallId == "9001");
        var storeText = File.ReadAllText(Path.Combine(ok.Folder, "call-writes.json"));
        check("token is never persisted in the store", !storeText.Contains(Token));
        check("credential ToString hides the token", !new HubSpotCredential(Portal, Token).ToString().Contains(Token));

        await ok.Outbox.EnqueueAsync(Ev(10, duration: 70));
        await ok.Outbox.ProcessAsync(ok.Sink, default);
        check("updated duration after Done patches the same engagement", ok.Http.Requests.Count == 2
            && ok.Http.Requests[1].Method == HttpMethod.Patch && ok.Http.Requests[1].Path == "/crm/v3/objects/calls/9001"
            && ok.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/crm/v3/objects/calls") == 1);

        var again = await ok.Service.ConfirmAndSendAsync(ReadyDraft(Ev(10)), default);
        check("confirming an already written call does not post again", again == OutboxState.Done && ok.Http.Requests.Count(r => r.Path == "/crm/v3/objects/calls") == 1);

        // --- unconfirmed: never sent ---
        var unconfirmed = Rig.Create(dir, "unconfirmed");
        await unconfirmed.Outbox.EnqueueAsync(Ev(20));
        await unconfirmed.Outbox.ProcessAsync(unconfirmed.Sink, default);
        check("unconfirmed event never reaches HubSpot", unconfirmed.Http.Requests.Count == 0 && unconfirmed.Outbox.Snapshot().Single().State == OutboxState.Failed);
        var draftOnly = ReadyDraft(Ev(21));
        check("an open draft writes nothing", unconfirmed.Store.Get(Ev(21).DurableKey) is null && unconfirmed.Http.Requests.Count == 0 && draftOnly.ValidationError is null);

        // --- timeout after commit: reconcile finds the call, no duplicate ---
        var timeout = Rig.Create(dir, "timeout");
        timeout.Http.NextCreate = FakeHubSpot.CreateMode.CommitThenTimeout;
        var tState = await timeout.Service.ConfirmAndSendAsync(ReadyDraft(Ev(30)), default);
        check("timeout after commit becomes Unknown, not Pending", tState == OutboxState.Unknown && timeout.Http.Calls.Count == 1);
        await timeout.Outbox.ProcessAsync(timeout.Sink, default);
        check("reconcile finds existing call by marker", timeout.Outbox.Snapshot().Single().State == OutboxState.Done
            && timeout.Store.Get(Ev(30).DurableKey)?.RemoteCallId == "9001");
        check("timeout after commit leaves exactly one call", timeout.Http.Calls.Count == 1
            && timeout.Http.Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/crm/v3/objects/calls") == 1
            && timeout.Http.Requests.Any(r => r.Path == "/crm/v3/objects/calls/search"));

        // --- search index lag: not found shortly after the POST is not trusted ---
        var lag = Rig.Create(dir, "lag");
        lag.Http.NextCreate = FakeHubSpot.CreateMode.CommitThenTimeout;
        lag.Http.SearchLagging = true;
        await lag.Service.ConfirmAndSendAsync(ReadyDraft(Ev(40)), default);
        await lag.Outbox.ProcessAsync(lag.Sink, default);
        check("empty search within grace keeps Unknown and does not re-post", lag.Outbox.Snapshot().Single().State == OutboxState.Unknown
            && lag.Http.Requests.Count(r => r.Path == "/crm/v3/objects/calls") == 1);
        lag.Http.SearchLagging = false;
        lag.Clock.AdvanceWithoutTimers(TimeSpan.FromMinutes(20));
        await lag.Outbox.ProcessAsync(lag.Sink, default);
        check("indexed call after grace is still found, no duplicate", lag.Outbox.Snapshot().Single().State == OutboxState.Done && lag.Http.Calls.Count == 1);

        var lost = Rig.Create(dir, "lost");
        lost.Http.NextCreate = FakeHubSpot.CreateMode.FailBeforeCommit;
        await lost.Service.ConfirmAndSendAsync(ReadyDraft(Ev(41)), default);
        await lost.Outbox.ProcessAsync(lost.Sink, default);
        check("not found within grace stays Unknown", lost.Outbox.Snapshot().Single().State == OutboxState.Unknown && lost.Http.Calls.Count == 0);
        lost.Clock.AdvanceWithoutTimers(TimeSpan.FromMinutes(20));
        await lost.Outbox.ProcessAsync(lost.Sink, default);
        check("not found after grace becomes Pending", lost.Outbox.Snapshot().Single().State == OutboxState.Pending);
        await lost.Outbox.ProcessAsync(lost.Sink, default);
        check("pending after verified absence is sent once", lost.Outbox.Snapshot().Single().State == OutboxState.Done && lost.Http.Calls.Count == 1);

        // --- 429: respect Retry-After, stay Pending ---
        var limited = Rig.Create(dir, "429");
        limited.Http.NextCreate = FakeHubSpot.CreateMode.RateLimited;
        var lState = await limited.Service.ConfirmAndSendAsync(ReadyDraft(Ev(50)), default);
        check("429 keeps the entry Pending", lState == OutboxState.Pending && limited.Http.Calls.Count == 0);
        var before = limited.Http.Requests.Count;
        await limited.Outbox.ProcessAsync(limited.Sink, default);
        check("429 Retry-After is respected", limited.Http.Requests.Count == before);
        limited.Clock.AdvanceWithoutTimers(TimeSpan.FromSeconds(31));
        await limited.Outbox.ProcessAsync(limited.Sink, default);
        check("after Retry-After the call is sent once", limited.Outbox.Snapshot().Single().State == OutboxState.Done && limited.Http.Calls.Count == 1);

        // --- 401: reconnect needed, stay Pending until new credentials ---
        var unauthorized = Rig.Create(dir, "401");
        unauthorized.Http.NextCreate = FakeHubSpot.CreateMode.Unauthorized;
        var uState = await unauthorized.Service.ConfirmAndSendAsync(ReadyDraft(Ev(60)), default);
        check("401 asks for reconnect and keeps Pending", uState == OutboxState.Pending && unauthorized.Sink.State == HubSpotConnectionState.NeedsReconnect);
        var beforeReconnect = unauthorized.Http.Requests.Count;
        await unauthorized.Outbox.ProcessAsync(unauthorized.Sink, default);
        check("no request while reconnect is needed", unauthorized.Http.Requests.Count == beforeReconnect);
        unauthorized.Credentials.Value = new HubSpotCredential(Portal, "fake-token-2");
        await unauthorized.Outbox.ProcessAsync(unauthorized.Sink, default);
        check("after reconnect the call is sent once", unauthorized.Sink.State == HubSpotConnectionState.Ready
            && unauthorized.Outbox.Snapshot().Single().State == OutboxState.Done && unauthorized.Http.Calls.Count == 1);

        // --- 5xx: may have committed, so Unknown + reconcile ---
        var serverError = Rig.Create(dir, "5xx");
        serverError.Http.NextCreate = FakeHubSpot.CreateMode.ServerErrorAfterCommit;
        var sState = await serverError.Service.ConfirmAndSendAsync(ReadyDraft(Ev(70)), default);
        check("5xx becomes Unknown", sState == OutboxState.Unknown);
        await serverError.Outbox.ProcessAsync(serverError.Sink, default);
        check("5xx reconcile finds the committed call", serverError.Outbox.Snapshot().Single().State == OutboxState.Done && serverError.Http.Calls.Count == 1);

        // --- restart with an InFlight entry ---
        var crash = Rig.Create(dir, "restart");
        crash.Http.NextCreate = FakeHubSpot.CreateMode.CommitThenBlock;
        var running = crash.Service.ConfirmAndSendAsync(ReadyDraft(Ev(80)), default);
        await crash.Http.Blocked.Task;
        var afterRestart = Rig.Create(dir, "restart", crash.Http, crash.Clock);
        check("restart turns InFlight into Unknown", afterRestart.Outbox.Snapshot().Single().State == OutboxState.Unknown);
        await afterRestart.Outbox.ProcessAsync(afterRestart.Sink, default);
        check("restart reconcile finds the call, no second POST", afterRestart.Outbox.Snapshot().Single().State == OutboxState.Done
            && crash.Http.Calls.Count == 1 && crash.Http.Requests.Count(r => r.Path == "/crm/v3/objects/calls") == 1);
        crash.Http.Release.SetResult();
        try { await running; } catch { /* the pre-restart instance is abandoned */ }

        // --- portal mismatch and disabled-by-default ---
        var mismatch = Rig.Create(dir, "portal");
        var otherPortal = CallWriteDraft.Create(Ev(90), [new CrmTarget("1111111", CrmObjectType.Contact, "101", "X")]);
        otherPortal.Outcome = CallBusinessOutcome.Talked;
        var mState = await mismatch.Service.ConfirmAndSendAsync(otherPortal, default);
        check("target in another portal is rejected without a request", mState == OutboxState.Failed && mismatch.Http.Requests.Count == 0);

        var disabled = Rig.Create(dir, "disabled");
        disabled.Credentials.Value = null;
        check("sink is not configured by default", disabled.Sink.State == HubSpotConnectionState.NotConfigured);
        var dState = await disabled.Service.ConfirmAndSendAsync(ReadyDraft(Ev(95)), default);
        check("not configured sends nothing and keeps Pending", dState == OutboxState.Pending && disabled.Http.Requests.Count == 0);

        // --- contact lookup for the draft ---
        var lookupHttp = new FakeHubSpot();
        lookupHttp.Contacts.Add(("301", "Žofie", "Testová", "Firma Test"));
        lookupHttp.Contacts.Add(("302", "Jan", "Test", ""));
        var lookup = new HubSpotContactLookup(lookupHttp, new FakeCredentials { Value = new HubSpotCredential(Portal, Token) });
        var found = await lookup.FindByPhoneAsync("+420 000 000 201", default);
        check("contact lookup returns every match for the number", found.Count == 2 && found.All(t => t.PortalId == Portal && t.ObjectType == CrmObjectType.Contact));
        check("contact lookup keeps unicode names", found[0].DisplayName == "Žofie Testová (Firma Test)" && found[1].DisplayName == "Jan Test");
        check("contact lookup is a read-only search", lookupHttp.Requests.Single().Path == "/crm/v3/objects/contacts/search");
        var noCreds = new HubSpotContactLookup(lookupHttp, new FakeCredentials());
        check("contact lookup without credentials does nothing", (await noCreds.FindByPhoneAsync("+420 000 000 201", default)).Count == 0 && lookupHttp.Requests.Count == 1);
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    internal sealed class FakeCredentials : IHubSpotCredentialStore
    {
        public HubSpotCredential? Value { get; set; }
        public bool IsSupported => true;
        public HubSpotCredential? Get() => Value;
        public void Save(HubSpotCredential credential) => Value = credential;
        public void Clear() => Value = null;
    }

    /// <summary>In-memory stand-in for the Calls/Contacts endpoints used by the sink.</summary>
    internal sealed class FakeHubSpot : IHubSpotHttp
    {
        public enum CreateMode { Normal, CommitThenTimeout, FailBeforeCommit, RateLimited, Unauthorized, ServerErrorAfterCommit, CommitThenBlock, Forbidden }

        public List<(HttpMethod Method, string Path, string? Body, string Token)> Requests { get; } = [];
        public Dictionary<string, string> Calls { get; } = [];
        public List<(string Id, string First, string Last, string Company)> Contacts { get; } = [];
        public CreateMode NextCreate { get; set; }
        public bool SearchLagging { get; set; }
        public Dictionary<string, string> AccountPortals { get; } = [];
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int nextId = 9001;

        public async Task<HubSpotHttpResponse> SendAsync(HttpMethod method, string path, string? jsonBody, string accessToken, CancellationToken cancellationToken)
        {
            Requests.Add((method, path, jsonBody, accessToken));
            if (method == HttpMethod.Post && path == "/crm/v3/objects/calls")
            {
                var mode = NextCreate;
                NextCreate = CreateMode.Normal;
                switch (mode)
                {
                    case CreateMode.RateLimited: return new HubSpotHttpResponse(429, "{}", TimeSpan.FromSeconds(30));
                    case CreateMode.Unauthorized: return new HubSpotHttpResponse(401, "{}");
                    case CreateMode.Forbidden: return new HubSpotHttpResponse(403, "{}");
                    case CreateMode.FailBeforeCommit: throw new TaskCanceledException("timeout");
                }
                var id = (nextId++).ToString();
                using (var doc = JsonDocument.Parse(jsonBody!))
                    Calls[id] = doc.RootElement.GetProperty("properties").GetProperty("hs_call_body").GetString()!;
                switch (mode)
                {
                    case CreateMode.CommitThenTimeout: throw new TaskCanceledException("timeout");
                    case CreateMode.ServerErrorAfterCommit: return new HubSpotHttpResponse(502, "{}");
                    case CreateMode.CommitThenBlock:
                        Blocked.SetResult();
                        await Release.Task;
                        throw new TaskCanceledException("abandoned");
                }
                return new HubSpotHttpResponse(201, JsonSerializer.Serialize(new { id }));
            }
            if (method == HttpMethod.Patch && path.StartsWith("/crm/v3/objects/calls/"))
            {
                var id = path["/crm/v3/objects/calls/".Length..];
                return Calls.ContainsKey(id) ? new HubSpotHttpResponse(200, JsonSerializer.Serialize(new { id })) : new HubSpotHttpResponse(404, "{}");
            }
            if (method == HttpMethod.Post && path == "/crm/v3/objects/calls/search")
            {
                using var doc = JsonDocument.Parse(jsonBody!);
                var token = doc.RootElement.GetProperty("filterGroups")[0].GetProperty("filters")[0].GetProperty("value").GetString()!;
                var results = SearchLagging ? [] : Calls.Where(c => c.Value.Contains(token))
                    .Select(c => new { id = c.Key, properties = new { hs_call_body = c.Value } }).ToArray();
                return new HubSpotHttpResponse(200, JsonSerializer.Serialize(new { total = results.Length, results }));
            }
            if (method == HttpMethod.Get && path == "/account-info/v3/details")
                return AccountPortals.TryGetValue(accessToken, out var portal)
                    ? new HubSpotHttpResponse(200, "{\"portalId\":" + portal + ",\"accountType\":\"STANDARD\"}")
                    : new HubSpotHttpResponse(401, "{}");
            if (method == HttpMethod.Post && path == "/crm/v3/objects/contacts/search")
            {
                var results = Contacts.Select(c => new { id = c.Id, properties = new { firstname = c.First, lastname = c.Last, company = c.Company } }).ToArray();
                return new HubSpotHttpResponse(200, JsonSerializer.Serialize(new { total = results.Length, results }));
            }
            return new HubSpotHttpResponse(400, "{}");
        }
    }
}
