// Synthetic data only (+420 000 000 xxx, fake company ids, fake tokens). A scripted fake HTTP layer stands in for Compass;
// no network, Compass account or MCP server is touched.
using System.Text.Json.Nodes;
using System.Web;
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;
using Sefirah.Services.Integrations.Compass;
using Sefirah.Services.Integrations.GoogleContacts;

static class CompassWritebackChecks
{
    private const string Refresh = "fake-refresh-token";

    internal sealed class FakeSettings : ICompassSettings
    {
        public bool CompassWriteBackEnabled { get; set; }
    }

    /// <summary>Scripted Compass: OAuth endpoints and the MCP endpoint. <see cref="Tool"/> answers tools/call (throw = timeout).</summary>
    internal sealed class FakeCompass : ICompassHttp
    {
        public readonly List<CompassHttpRequest> Requests = [];
        public Func<string, JsonObject, CompassHttpResponse>? Tool;
        public Func<CompassHttpRequest, CompassHttpResponse>? TokenEndpoint;
        public Func<CompassHttpRequest, CompassHttpResponse>? Registration;
        public int TokenIssued;
        public bool Sse;

        public List<JsonObject> ToolCalls(string name) => Requests
            .Where(r => r.Url == CompassOAuthClient.Resource && r.JsonBody is not null)
            .Select(r => JsonNode.Parse(r.JsonBody!)!.AsObject())
            .Where(b => (string?)b["method"] == "tools/call" && (string?)b["params"]!["name"] == name)
            .Select(b => b["params"]!["arguments"]!.AsObject())
            .ToList();

        public Task<CompassHttpResponse> SendAsync(CompassHttpRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.Url == CompassOAuthClient.RegistrationEndpoint)
                return Task.FromResult(Registration?.Invoke(request) ?? new CompassHttpResponse(201, """{"client_id":"fake-client-1"}"""));
            if (request.Url == CompassOAuthClient.TokenEndpoint)
            {
                if (TokenEndpoint is not null)
                    return Task.FromResult(TokenEndpoint(request));
                TokenIssued++;
                return Task.FromResult(new CompassHttpResponse(200, $$"""{"access_token":"fake-access-{{TokenIssued}}","expires_in":3600,"refresh_token":"{{Refresh}}"}"""));
            }
            if (request.Url == CompassOAuthClient.RevocationEndpoint)
                return Task.FromResult(new CompassHttpResponse(200, ""));
            var body = JsonNode.Parse(request.JsonBody!)!.AsObject();
            var method = (string?)body["method"];
            if (method == "initialize")
                return Task.FromResult(new CompassHttpResponse(200, "{\"jsonrpc\":\"2.0\",\"id\":" + body["id"] + ",\"result\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}}}", "application/json", SessionId: "fake-session"));
            if (method == "notifications/initialized")
                return Task.FromResult(new CompassHttpResponse(202, ""));
            var response = Tool!((string)body["params"]!["name"]!, body);
            return Task.FromResult(response);
        }

        public CompassHttpResponse Ok(JsonObject request, string structuredJson)
        {
            var json = "{\"jsonrpc\":\"2.0\",\"id\":" + request["id"] + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"structuredContent\":" + structuredJson + "}}";
            return Sse ? new CompassHttpResponse(200, "event: message\ndata: " + json + "\n\n", "text/event-stream") : new CompassHttpResponse(200, json, "application/json");
        }

        public static CompassHttpResponse ToolError(JsonObject request, string text) =>
            new(200, new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = request["id"]!.GetValue<int>(),
                ["result"] = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }
            }.ToJsonString(), "application/json");
    }

    /// <summary>Counts waits like the loopback receiver: a wait with a cancelled token is what closes the listener.</summary>
    internal sealed class ListenerProbe : IAuthorizationCodeReceiver
    {
        public int CancelledWaits;
        public int OpenWaits;
        public string RedirectUri => "http://127.0.0.1:49154/";
        public Task<AuthorizationCallback> WaitForCallbackAsync(Uri authorizationUrl, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                CancelledWaits++;
                return Task.FromCanceled<AuthorizationCallback>(cancellationToken);
            }
            OpenWaits++;
            return Task.FromResult(new AuthorizationCallback(null, null, "unexpected"));
        }
    }

    private static CompassHttpResponse RpcError(JsonObject request, int code, string message) =>
        new(200, new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = request["id"]!.GetValue<int>(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        }.ToJsonString(), "application/json");

    internal sealed class Rig
    {
        public required ManualClock Clock { get; init; }
        public required FakeCompass Http { get; init; }
        public required FakeSettings Settings { get; init; }
        public required GoogleContactsChecks.FakeSecrets Secrets { get; init; }
        public required CompassOAuthClient Auth { get; init; }
        public required CompassWriteStore Store { get; init; }
        public required CallOutbox Outbox { get; init; }
        public required CompassCallSink Sink { get; init; }
        public required CompassCallService Service { get; init; }

        public static Rig Create(string dir, string name, bool enabled = true, bool connected = true, IAuthorizationCodeReceiver? receiver = null)
        {
            var folder = Path.Combine(dir, name);
            Directory.CreateDirectory(folder);
            var clock = HubSpotWritebackChecks.NewClock();
            var http = new FakeCompass();
            var secrets = new GoogleContactsChecks.FakeSecrets();
            if (connected)
            {
                secrets.Set(CompassOAuthClient.ClientIdKey, "fake-client-1");
                secrets.Set(CompassOAuthClient.RefreshTokenKey, Refresh);
            }
            var settings = new FakeSettings { CompassWriteBackEnabled = enabled };
            var auth = new CompassOAuthClient(secrets, http, clock, receiver ?? new GoogleContactsChecks.FakeReceiver(s => new AuthorizationCallback("code", s, null)), new GoogleContactsChecks.FakeBrowser());
            var mcp = new CompassMcpClient(http, auth);
            var store = new CompassWriteStore(Path.Combine(folder, "compass-writes.json"));
            var outbox = new CallOutbox(Path.Combine(folder, "compass-outbox.json"), clock);
            var sink = new CompassCallSink(mcp, auth, settings, store, clock);
            return new Rig
            {
                Clock = clock, Http = http, Settings = settings, Secrets = secrets, Auth = auth, Store = store, Outbox = outbox, Sink = sink,
                Service = new CompassCallService(outbox, store, sink, mcp, settings, clock)
            };
        }

        public DateOnly Today => DateOnly.FromDateTime(Clock.GetLocalNow().DateTime);
    }

    private static CallEvent Ev(long id, long duration = 65) =>
        CallEvent.Create("devA", id, "+420 000 000 301", isOutgoing: true, technicalState: "Outgoing",
            timestampMillis: 1_800_000_000_000, durationSeconds: duration);

    private static readonly CompassClient Acme = new("9000000001", "Firma Test A", "a.example");
    private static readonly CompassClient Beta = new("9000000002", "Firma Test B", "b.example");

    private static CompassCallDraft Ready(CallEvent ev, string note = "Poslat ceník")
    {
        var draft = CompassCallDraft.Create(ev, Acme);
        draft.Select(Acme);
        draft.Outcome = CompassOutcome.Talked;
        draft.Note = note;
        return draft;
    }

    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-compass-checks-" + Guid.NewGuid().ToString("N"));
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

    private static async Task RunIn(string dir, Action<string, bool> check)
    {
        // --- off by default: nothing searched, stored or sent ---
        var off = Rig.Create(dir, "off", enabled: false);
        check("Compass: setting is off by default", !new FakeSettings().CompassWriteBackEnabled && off.Sink.State == CompassConnectionState.Disabled);
        var offThrew = false;
        try { await off.Service.ConfirmAndSendAsync(Ready(Ev(1)), CancellationToken.None); }
        catch (InvalidOperationException) { offThrew = true; }
        var offSearch = await off.Service.SearchClientsAsync("Firma", CancellationToken.None);
        check("Compass: off by default sends nothing", offThrew && offSearch.Status == CompassSearchStatus.Disabled && off.Http.Requests.Count == 0
            && off.Store.Get(Ev(1).DurableKey) is null && off.Outbox.Snapshot().Count == 0);
        check("Compass: sink never sends an unconfirmed call", await off.Sink.SendAsync(Ev(1), CancellationToken.None) == SinkOutcome.Rejected && off.Http.Requests.Count == 0);
        off.Store.SaveConfirmation(Ready(Ev(1)).Confirm(DateTimeOffset.UnixEpoch, DateOnly.MinValue));
        check("Compass: sink defers a confirmed call without HTTP while off", await off.Sink.SendAsync(Ev(1), CancellationToken.None) == SinkOutcome.Deferred
            && off.Http.Requests.Count == 0 && off.Store.Get(Ev(1).DurableKey)?.FirstSendAttemptUtc is null);

        // --- draft rules: tel: call has no client; search results are never picked automatically ---
        var tel = CompassCallDraft.Create(Ev(2));
        tel.Outcome = CompassOutcome.NotReached;
        check("Compass: tel: call starts without a client", tel.SelectedClient is null && tel.GetValidationError(DateOnly.MinValue) is { } e1 && e1.Contains("Vyhledejte"));
        tel.SetSearchResults([Acme]);
        check("Compass: single search result is not auto-selected", tel.SelectedClient is null && tel.RequiresClientChoice);
        tel.SetSearchResults([Acme, Beta]);
        check("Compass: ambiguous client requires a choice", tel.RequiresClientChoice && tel.GetValidationError(DateOnly.MinValue) == "Vyberte klienta z nalezených.");
        check("Compass: cannot select a client that was not shown", !tel.Select(new CompassClient("9000000099", "Jiná", null)) && tel.SelectedClient is null);
        check("Compass: user pick is accepted", tel.Select(Beta) && tel.GetValidationError(DateOnly.MinValue) is null);
        tel.SetSearchResults([Acme]);
        check("Compass: a new search clears a pick it no longer contains", tel.SelectedClient is null);
        var dialed = CompassCallDraft.Create(Ev(3), Acme);
        check("Compass: dial context client is offered but not preselected", dialed.SelectedClient is null && dialed.DialContextClient == Acme
            && dialed.GetValidationError(DateOnly.MinValue) is { } e2 && e2.Contains("z odkazu"));
        dialed.SetSearchResults([Beta]);
        check("Compass: dial context client can be picked and survives a search", dialed.Select(Acme) && dialed.SelectedClient == Acme
            && dialed.GetValidationError(DateOnly.MinValue) == "Vyberte výsledek hovoru.");
        var noOutcome = CompassCallDraft.Create(Ev(3), Acme);
        noOutcome.Select(Acme);
        check("Compass: outcome is never preset", noOutcome.Outcome is null && noOutcome.GetValidationError(DateOnly.MinValue) == "Vyberte výsledek hovoru.");
        check("Compass: outcome vocabulary", string.Join(",", Enum.GetValues<CompassOutcome>().Select(CompassOutcomeText.ToCzech))
            == "Nedovoláno,Mluvili jsme,Zájem,Bez zájmu,Schůzka domluvena,Vyhráno");

        // --- text limits enforced, never trimmed silently ---
        var longDraft = Ready(Ev(4), new string('x', 2000));
        var longError = longDraft.GetValidationError(DateOnly.MinValue);
        var longThrew = false;
        try { longDraft.Confirm(DateTimeOffset.UnixEpoch, DateOnly.MinValue); } catch (InvalidOperationException) { longThrew = true; }
        check("Compass: text over 2000 chars is refused", longError is not null && longError.Contains("2000") && longThrew);
        var fits = Ready(Ev(4), new string('x', 2000 - Ready(Ev(4), "").BuildText().Length - 1));
        check("Compass: text of exactly 2000 chars is accepted", fits.BuildText().Length == 2000 && fits.GetValidationError(DateOnly.MinValue) is null);
        var step = Ready(Ev(4));
        step.NextStep = new CompassNextStep(new string('y', 201), new DateOnly(2030, 1, 2), CompassTurn.Me);
        check("Compass: next step over 200 chars is refused", step.GetValidationError(new DateOnly(2030, 1, 1)) is { } se && se.Contains("200"));
        step.NextStep = new CompassNextStep("Zavolat znovu", new DateOnly(2029, 12, 31), CompassTurn.Client);
        check("Compass: next step due in the past is refused", step.GetValidationError(new DateOnly(2030, 1, 1)) is not null);
        step.NextStep = new CompassNextStep("Zavolat znovu", DateOnly.MinValue, CompassTurn.Client);
        check("Compass: next step without a date asks for one", step.GetValidationError(new DateOnly(2030, 1, 1)) == "Vyberte termín dalšího kroku.");

        // --- draft -> confirm -> exactly one log_client_contact ---
        var rig = Rig.Create(dir, "happy");
        rig.Http.Tool = (name, req) => rig.Http.Ok(req, """{"zapis_id":555,"kanal":"call"}""");
        var draft = Ready(Ev(10));
        draft.NextStep = new CompassNextStep("Poslat nabídku", rig.Today.AddDays(2), CompassTurn.Me);
        check("Compass: nothing sent before confirm", rig.Http.Requests.Count == 0);
        var state = await rig.Service.ConfirmAndSendAsync(draft, CancellationToken.None);
        var calls = rig.Http.ToolCalls(CompassCallSink.ToolName);
        var args = calls.FirstOrDefault();
        check("Compass: confirm sends exactly one log_client_contact", state == OutboxState.Done && calls.Count == 1);
        check("Compass: arguments carry client, call channel, text and next step",
            args is not null && (string?)args["company_id"] == Acme.CompanyId && (string?)args["channel"] == "call"
            && ((string?)args["text"])!.StartsWith("Výsledek: Mluvili jsme\nHovor odchozí, délka 1 min 5 s", StringComparison.Ordinal)
            && ((string?)args["text"])!.EndsWith("Poslat ceník", StringComparison.Ordinal)
            && (string?)args["occurred_at"] == "2027-01-15T08:00:00Z"
            && (string?)args["next_step"]!["turn"] == "me" && (string?)args["next_step"]!["text"] == "Poslat nabídku");
        var key = (string?)args?["idempotency_key"];
        check("Compass: idempotency key is valid and has no phone number", key is { Length: >= 8 and <= 100 }
            && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '-') && !key.Contains("000000301"));
        check("Compass: idempotency key is stable", key == CompassCallDraft.IdempotencyKey(Ev(10).DurableKey, 1)
            && key != CompassCallDraft.IdempotencyKey(Ev(11).DurableKey, 1));
        check("Compass: remote entry id stored", rig.Store.Get(Ev(10).DurableKey)?.RemoteEntryId == "555");
        await rig.Service.ConfirmAndSendAsync(Ready(Ev(10), "jiný text"), CancellationToken.None);
        await rig.Outbox.EnqueueAsync(Ev(10, duration: 99)); // re-imported with a new duration: version bump
        await rig.Outbox.ProcessAsync(rig.Sink, CancellationToken.None);
        check("Compass: second confirm and a re-imported version never log twice", rig.Http.ToolCalls(CompassCallSink.ToolName).Count == 1
            && rig.Store.Get(Ev(10).DurableKey)!.Confirmation.Note == "Poslat ceník");
        check("Compass: tokens are not in request descriptions", rig.Http.Requests.All(r => !r.ToString().Contains("fake-access")));

        // --- SSE responses are understood ---
        var sse = Rig.Create(dir, "sse");
        sse.Http.Sse = true;
        sse.Http.Tool = (name, req) => sse.Http.Ok(req, """{"zapis_id":"z-1"}""");
        check("Compass: SSE tool response delivered", await sse.Service.ConfirmAndSendAsync(Ready(Ev(12)), CancellationToken.None) == OutboxState.Done
            && sse.Store.Get(Ev(12).DurableKey)?.RemoteEntryId == "z-1");

        // --- timeout -> Unknown -> replay with the SAME key ---
        var slow = Rig.Create(dir, "timeout");
        var attempt = 0;
        slow.Http.Tool = (name, req) => ++attempt == 1 ? throw new TimeoutException() : slow.Http.Ok(req, """{"zapis_id":7}""");
        var first = await slow.Service.ConfirmAndSendAsync(Ready(Ev(20)), CancellationToken.None);
        check("Compass: timeout leaves the write Unknown", first == OutboxState.Unknown && slow.Http.ToolCalls(CompassCallSink.ToolName).Count == 1);
        await slow.Outbox.ProcessAsync(slow.Sink, CancellationToken.None); // reconcile: within the window -> safe replay
        await slow.Outbox.ProcessAsync(slow.Sink, CancellationToken.None);
        var replays = slow.Http.ToolCalls(CompassCallSink.ToolName);
        check("Compass: retry after timeout reuses the idempotency key", replays.Count == 2
            && (string?)replays[0]["idempotency_key"] == (string?)replays[1]["idempotency_key"]
            && slow.Service.GetEffectiveState(Ev(20).DurableKey) == OutboxState.Done);
        var late = Rig.Create(dir, "late");
        late.Http.Tool = (name, req) => throw new TimeoutException();
        await late.Service.ConfirmAndSendAsync(Ready(Ev(21)), CancellationToken.None);
        late.Clock.AdvanceWithoutTimers(TimeSpan.FromHours(24));
        late.Http.Tool = (name, req) => late.Http.Ok(req, "{}");
        await late.Outbox.ProcessAsync(late.Sink, CancellationToken.None);
        check("Compass: no replay after the 24 h key window (stays Unknown)", late.Http.ToolCalls(CompassCallSink.ToolName).Count == 1
            && late.Service.GetEffectiveState(Ev(21).DurableKey) == OutboxState.Unknown);
        var server = Rig.Create(dir, "5xx");
        server.Http.Tool = (name, req) => new CompassHttpResponse(502, "");
        check("Compass: 5xx is Unknown", await server.Service.ConfirmAndSendAsync(Ready(Ev(22)), CancellationToken.None) == OutboxState.Unknown);
        var internalError = Rig.Create(dir, "rpc-internal");
        internalError.Http.Tool = (name, req) => RpcError(req, -32603, "Internal error");
        check("Compass: JSON-RPC internal error is Unknown (may be committed), not Failed",
            await internalError.Service.ConfirmAndSendAsync(Ready(Ev(23)), CancellationToken.None) == OutboxState.Unknown
            && !internalError.Service.CanReconfirm(Ev(23).DurableKey));
        var invalidParams = Rig.Create(dir, "rpc-params");
        invalidParams.Http.Tool = (name, req) => RpcError(req, -32602, "Invalid params");
        check("Compass: JSON-RPC invalid params is Failed", await invalidParams.Service.ConfirmAndSendAsync(Ready(Ev(24)), CancellationToken.None) == OutboxState.Failed);
        var protocolHeader = internalError.Http.Requests.Where(r => r.Url == CompassOAuthClient.Resource).ToList();
        check("Compass: MCP-Protocol-Version on every request after initialize, incl. notifications/initialized",
            protocolHeader.Count >= 3 && protocolHeader[0].Headers?.ContainsKey("MCP-Protocol-Version") == false
            && protocolHeader.Skip(1).All(r => r.Headers?.GetValueOrDefault("MCP-Protocol-Version") == CompassMcpClient.ProtocolVersion));

        // --- 401 / expired token -> refresh, else re-auth ---
        var expired = Rig.Create(dir, "401");
        var seen401 = false;
        expired.Http.Tool = (name, req) =>
        {
            if (!seen401) { seen401 = true; return new CompassHttpResponse(401, ""); }
            return expired.Http.Ok(req, """{"zapis_id":8}""");
        };
        var refreshed = await expired.Service.ConfirmAndSendAsync(Ready(Ev(30)), CancellationToken.None);
        var after401 = expired.Http.ToolCalls(CompassCallSink.ToolName);
        check("Compass: 401 refreshes the token once and repeats the same request", refreshed == OutboxState.Done && after401.Count == 2
            && (string?)after401[0]["idempotency_key"] == (string?)after401[1]["idempotency_key"] && expired.Http.TokenIssued == 2);
        var revoked = Rig.Create(dir, "revoked");
        revoked.Http.TokenEndpoint = _ => new CompassHttpResponse(400, """{"error":"invalid_grant"}""");
        revoked.Http.Tool = (name, req) => revoked.Http.Ok(req, "{}");
        var reauth = await revoked.Service.ConfirmAndSendAsync(Ready(Ev(31)), CancellationToken.None);
        check("Compass: revoked refresh token -> re-auth path, nothing sent, stays Pending", reauth == OutboxState.Pending
            && revoked.Sink.State == CompassConnectionState.NotConnected && revoked.Secrets.Get(CompassOAuthClient.RefreshTokenKey) is null
            && revoked.Http.ToolCalls(CompassCallSink.ToolName).Count == 0 && revoked.Store.Get(Ev(31).DurableKey)?.FirstSendAttemptUtc is null);
        var tokenDown = Rig.Create(dir, "token-5xx");
        tokenDown.Http.TokenEndpoint = _ => new CompassHttpResponse(503, "");
        tokenDown.Http.Tool = (name, req) => tokenDown.Http.Ok(req, """{"zapis_id":11}""");
        var downState = await tokenDown.Service.ConfirmAndSendAsync(Ready(Ev(33)), CancellationToken.None);
        check("Compass: token endpoint 5xx -> nothing sent, Pending (not Unknown), replay window not started", downState == OutboxState.Pending
            && tokenDown.Http.ToolCalls(CompassCallSink.ToolName).Count == 0 && tokenDown.Store.Get(Ev(33).DurableKey)?.FirstSendAttemptUtc is null
            && tokenDown.Secrets.Get(CompassOAuthClient.RefreshTokenKey) == Refresh);
        tokenDown.Http.TokenEndpoint = _ => throw new TimeoutException();
        await tokenDown.Outbox.ProcessAsync(tokenDown.Sink, CancellationToken.None);
        check("Compass: token endpoint timeout -> still Pending, nothing sent", tokenDown.Service.GetEffectiveState(Ev(33).DurableKey) == OutboxState.Pending
            && tokenDown.Http.ToolCalls(CompassCallSink.ToolName).Count == 0 && tokenDown.Store.Get(Ev(33).DurableKey)?.FirstSendAttemptUtc is null);
        tokenDown.Http.TokenEndpoint = null;
        await tokenDown.Outbox.ProcessAsync(tokenDown.Sink, CancellationToken.None);
        check("Compass: after the token endpoint recovers the write is sent", tokenDown.Service.GetEffectiveState(Ev(33).DurableKey) == OutboxState.Done
            && tokenDown.Http.ToolCalls(CompassCallSink.ToolName).Count == 1);
        var searchDown = Rig.Create(dir, "token-search");
        searchDown.Http.TokenEndpoint = _ => new CompassHttpResponse(502, "");
        check("Compass: search with token endpoint down fails visibly", (await searchDown.Service.SearchClientsAsync("Firma", CancellationToken.None)).Status == CompassSearchStatus.Failed);
        var always401 = Rig.Create(dir, "always401");
        always401.Http.Tool = (name, req) => new CompassHttpResponse(401, "");
        check("Compass: persistent 401 -> NeedsReconnect, Pending", await always401.Service.ConfirmAndSendAsync(Ready(Ev(32)), CancellationToken.None) == OutboxState.Pending
            && always401.Sink.State == CompassConnectionState.NeedsReconnect);

        // --- 429 -> backoff ---
        var limited = Rig.Create(dir, "429");
        var limit = true;
        limited.Http.Tool = (name, req) => limit ? new CompassHttpResponse(429, "", RetryAfter: TimeSpan.FromSeconds(30)) : limited.Http.Ok(req, """{"zapis_id":9}""");
        check("Compass: 429 keeps the write Pending", await limited.Service.ConfirmAndSendAsync(Ready(Ev(40)), CancellationToken.None) == OutboxState.Pending);
        limit = false;
        await limited.Outbox.ProcessAsync(limited.Sink, CancellationToken.None);
        check("Compass: no request during Retry-After", limited.Http.ToolCalls(CompassCallSink.ToolName).Count == 1);
        limited.Clock.AdvanceWithoutTimers(TimeSpan.FromSeconds(31));
        await limited.Outbox.ProcessAsync(limited.Sink, CancellationToken.None);
        var limitedCalls = limited.Http.ToolCalls(CompassCallSink.ToolName);
        check("Compass: sent after the backoff with the same key", limitedCalls.Count == 2
            && (string?)limitedCalls[0]["idempotency_key"] == (string?)limitedCalls[1]["idempotency_key"]
            && limited.Service.GetEffectiveState(Ev(40).DurableKey) == OutboxState.Done);

        // --- tool error -> Failed; a corrected confirmation gets a new key ---
        var reject = Rig.Create(dir, "reject");
        reject.Http.Tool = (name, req) => FakeCompass.ToolError(req, "Klient nenalezen.");
        check("Compass: tool error is Failed and not retried", await reject.Service.ConfirmAndSendAsync(Ready(Ev(50)), CancellationToken.None) == OutboxState.Failed
            && reject.Store.Get(Ev(50).DurableKey)?.RejectReason == "Klient nenalezen.");
        await reject.Outbox.ProcessAsync(reject.Sink, CancellationToken.None);
        check("Compass: Failed is not re-sent automatically", reject.Http.ToolCalls(CompassCallSink.ToolName).Count == 1 && reject.Service.CanReconfirm(Ev(50).DurableKey));
        reject.Http.Tool = (name, req) => reject.Http.Ok(req, """{"zapis_id":10}""");
        var corrected = CompassCallDraft.Create(Ev(50));
        corrected.SetSearchResults([Beta]);
        corrected.Select(Beta);
        corrected.Outcome = CompassOutcome.Interested;
        var fixedState = await reject.Service.ConfirmAndSendAsync(corrected, CancellationToken.None);
        var rejectCalls = reject.Http.ToolCalls(CompassCallSink.ToolName);
        check("Compass: reconfirm after rejection sends once with a new key", fixedState == OutboxState.Done && rejectCalls.Count == 2
            && (string?)rejectCalls[1]["company_id"] == Beta.CompanyId && (string?)rejectCalls[0]["idempotency_key"] != (string?)rejectCalls[1]["idempotency_key"]);

        // --- client search (read-only) ---
        var search = Rig.Create(dir, "search");
        search.Http.Tool = (name, req) => search.Http.Ok(req, """{"klienti":[{"company_id":"9000000001","nazev":"Firma Test A","domena":"a.example"},{"id":9000000002,"name":"Firma Test B"},{"company_id":"bad id!","nazev":"x"}]}""");
        var found = await search.Service.SearchClientsAsync("Firma", CancellationToken.None);
        check("Compass: search parses clients and skips invalid ids", found.Status == CompassSearchStatus.Ok && found.Clients.Count == 2
            && found.Clients[0] == Acme && found.Clients[1].CompanyId == "9000000002");
        check("Compass: search uses search_clients with the typed text", (string?)search.Http.ToolCalls(CompassCallService.SearchToolName).Single()["dotaz"] == "Firma"
            && search.Http.ToolCalls(CompassCallSink.ToolName).Count == 0);
        check("Compass: too short query is not sent", (await search.Service.SearchClientsAsync("F", CancellationToken.None)).Status == CompassSearchStatus.Failed
            && search.Http.ToolCalls(CompassCallService.SearchToolName).Count == 1);

        // --- dial context -> prefill; tel: -> none ---
        var store = new Sefirah.Services.ContactContextStore(TimeProvider.System);
        store.Remember(new DialRequestV1("req-000001", "+420000000301", DialSource.Compass, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2),
            new Sefirah.Data.Models.CrmIdentity(null, "client", "9000000001"), null, null));
        var prefill = DialContextAdapter.CompassClientFor(store.FindByNumber("+420000000301"));
        check("Compass: sefirah:dial context prefills the client", prefill?.CompanyId == "9000000001");
        store.Remember(new DialRequestV1("req-000002", "+420000000302", DialSource.Tel, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2), null, null, null));
        check("Compass: tel: context prefills nothing", DialContextAdapter.CompassClientFor(store.FindByNumber("+420000000302")) is null);

        // --- OAuth: DCR + PKCE + loopback, issuer and state checks ---
        var signIn = Rig.Create(dir, "oauth", connected: false);
        var receiver = new GoogleContactsChecks.FakeReceiver(s => new AuthorizationCallback("fake-code", s, null, CompassOAuthClient.Issuer));
        var oauth = new CompassOAuthClient(signIn.Secrets, signIn.Http, signIn.Clock, receiver, new GoogleContactsChecks.FakeBrowser());
        var connected = await oauth.ConnectAsync(CancellationToken.None);
        var register = JsonNode.Parse(signIn.Http.Requests.First(r => r.Url == CompassOAuthClient.RegistrationEndpoint).JsonBody!)!;
        var authQuery = HttpUtility.ParseQueryString(new Uri(receiver.LastAuthUrl!).Query);
        var tokenForm = signIn.Http.Requests.First(r => r.Url == CompassOAuthClient.TokenEndpoint).Form!;
        check("Compass OAuth: registers as Sefirah, public client, loopback redirect", (string?)register["client_name"] == "Sefirah"
            && (string?)register["token_endpoint_auth_method"] == "none" && (string?)register["redirect_uris"]![0] == receiver.RedirectUri);
        check("Compass OAuth: PKCE S256, scope and resource in the authorization URL", authQuery["code_challenge_method"] == "S256"
            && authQuery["code_challenge"]?.Length == 43 && authQuery["scope"] == CompassOAuthClient.Scope && authQuery["resource"] == CompassOAuthClient.Resource
            && authQuery["client_id"] == "fake-client-1");
        check("Compass OAuth: code exchange sends the verifier and stores credentials", connected.Status == ConnectStatus.Connected
            && tokenForm["code_verifier"].Length >= 43 && GoogleOAuthClient.CreateCodeChallenge(tokenForm["code_verifier"]) == authQuery["code_challenge"]
            && signIn.Secrets.Get(CompassOAuthClient.RefreshTokenKey) == Refresh && oauth.IsConnected);
        var mixup = Rig.Create(dir, "oauth-iss", connected: false);
        var bad = new CompassOAuthClient(mixup.Secrets, mixup.Http, mixup.Clock,
            new GoogleContactsChecks.FakeReceiver(s => new AuthorizationCallback("fake-code", s, null, "https://evil.example")), new GoogleContactsChecks.FakeBrowser());
        check("Compass OAuth: issuer mismatch is refused", (await bad.ConnectAsync(CancellationToken.None)).Code == "ISSUER_MISMATCH" && !bad.IsConnected);
        var forged = new CompassOAuthClient(mixup.Secrets, mixup.Http, mixup.Clock,
            new GoogleContactsChecks.FakeReceiver(_ => new AuthorizationCallback("fake-code", "forged", null)), new GoogleContactsChecks.FakeBrowser());
        check("Compass OAuth: state mismatch is refused", (await forged.ConnectAsync(CancellationToken.None)).Code == "STATE_MISMATCH");
        var noIss = new CompassOAuthClient(mixup.Secrets, mixup.Http, mixup.Clock,
            new GoogleContactsChecks.FakeReceiver(s => new AuthorizationCallback("fake-code", s, null)), new GoogleContactsChecks.FakeBrowser());
        check("Compass OAuth: missing iss is refused (RFC 9207)", (await noIss.ConnectAsync(CancellationToken.None)).Code == "MISSING_ISS" && !noIss.IsConnected);
        var refusedRegistration = Rig.Create(dir, "oauth-register", connected: false);
        refusedRegistration.Http.Registration = _ => new CompassHttpResponse(403, """{"error":"invalid_client_metadata"}""");
        var listening = new ListenerProbe();
        var refused = new CompassOAuthClient(refusedRegistration.Secrets, refusedRegistration.Http, refusedRegistration.Clock, listening, new GoogleContactsChecks.FakeBrowser());
        check("Compass OAuth: failed registration closes the loopback listener", (await refused.ConnectAsync(CancellationToken.None)).Code == "REGISTER_403"
            && listening.CancelledWaits == 1 && listening.OpenWaits == 0);
        var denied = new CompassOAuthClient(mixup.Secrets, mixup.Http, mixup.Clock,
            new GoogleContactsChecks.FakeReceiver(s => new AuthorizationCallback(null, s, "access_denied")), new GoogleContactsChecks.FakeBrowser());
        check("Compass OAuth: consent denied is a cancel", (await denied.ConnectAsync(CancellationToken.None)).Status == ConnectStatus.Cancelled);
        await oauth.DisconnectAsync(CancellationToken.None);
        check("Compass OAuth: disconnect removes credentials and revokes", !oauth.IsConnected
            && signIn.Http.Requests.Any(r => r.Url == CompassOAuthClient.RevocationEndpoint));
    }
}
