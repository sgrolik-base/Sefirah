using System.Text.RegularExpressions;
using Sefirah.Data.Models;
using Sefirah.Services;
using Sefirah.Utils;

// Review fixes for DialRequest v1: expiry while waiting, persisted replay guard, dispatch decision,
// untrusted context hints, strict return URL. Synthetic numbers only (+420 000 000 xxx).
static class DialFixChecks
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    static DialRequestV1 Request(string id = "req-0001-abcd", string number = "+420000000101", int lifetimeSeconds = 120, string extra = "")
    {
        var uri = $"sefirah:dial?v=1&id={id}&n={Uri.EscapeDataString(number)}&src=hubspot&ts={Now.ToUnixTimeSeconds()}&exp={Now.ToUnixTimeSeconds() + lifetimeSeconds}{extra}";
        return DialRequestParser.Parse(uri, Now).Request!;
    }

    static ExternalActivation Activation(DialRequestV1? request, DateTimeOffset receivedAt, string id = "activation-1") =>
        new(id, new ExternalLink(false, [request?.Number ?? "+420000000101"], null) { DialRequest = request }, false) { ReceivedAt = receivedAt };

    public static async Task Run(Action<string, bool> check)
    {
        // 1. A pending request is never dialled after its own expiry, even when the device arrives later.
        var clock = new ManualClock();
        clock.AdvanceWithoutTimers(Now - DateTimeOffset.UnixEpoch);
        var calls = 0;
        var coordinator = new ExternalDialCoordinator(clock, (_, _, _, _) => { calls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        coordinator.Request("dialrequest:req-exp-0001", "+420000000101", null, null, true, false, TimeSpan.Zero, Now.AddSeconds(10));
        clock.AdvanceWithoutTimers(TimeSpan.FromSeconds(30));
        coordinator.DeviceReady("A", "T");
        await Task.Yield();
        check("dialrequest device ready after exp does not dial", coordinator.Status == ExternalDialStatus.Expired && calls == 0);

        var clock2 = new ManualClock();
        clock2.AdvanceWithoutTimers(Now - DateTimeOffset.UnixEpoch);
        var calls2 = 0;
        var coordinator2 = new ExternalDialCoordinator(clock2, (_, _, _, _) => { calls2++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        coordinator2.Request("dialrequest:req-exp-0002", "+420000000101", null, null, true, false, TimeSpan.Zero, Now.AddSeconds(10));
        clock2.Advance(TimeSpan.FromSeconds(11));
        await Task.Yield();
        await Task.Delay(20);
        check("dialrequest wait timer honours exp", coordinator2.Status == ExternalDialStatus.Expired && calls2 == 0);

        var calls3 = 0;
        var clock3 = new ManualClock();
        clock3.AdvanceWithoutTimers(Now - DateTimeOffset.UnixEpoch);
        var coordinator3 = new ExternalDialCoordinator(clock3, (_, _, _, _) => { calls3++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        check("dialrequest already past exp is expired at request", coordinator3.Request("dialrequest:req-exp-0003", "+420000000101", null, null, true, true, TimeSpan.Zero, Now)
            && coordinator3.Status == ExternalDialStatus.Expired && calls3 == 0);
        coordinator3.Request("dialrequest:req-exp-0004", "+420000000101", null, null, true, false, TimeSpan.Zero, Now.AddSeconds(100));
        clock3.AdvanceWithoutTimers(TimeSpan.FromSeconds(5));
        coordinator3.DeviceReady("A", "T");
        await Task.Yield();
        check("dialrequest device ready before exp dials once", calls3 == 1 && coordinator3.Status == ExternalDialStatus.Submitted);
        check("coordinator reports seen ids", coordinator3.HasSeen("dialrequest:req-exp-0004") && !coordinator3.HasSeen("dialrequest:req-exp-9999"));

        // 2. Replay guard persists across app restarts (new guard instance on the same stored text).
        string? stored = null;
        DialRequestReplayGuard NewGuard() => new(() => stored, v => stored = v);
        var request = Request();
        check("replay guard accepts first id", NewGuard().TryAccept(request, Now));
        check("replay guard rejects replay after restart", !NewGuard().TryAccept(request, Now.AddSeconds(30)) && NewGuard().HasSeen(request.RequestId, Now.AddSeconds(30)));
        check("replay guard accepts a different id", NewGuard().TryAccept(Request(id: "req-0002-abcd"), Now.AddSeconds(31)));
        NewGuard().TryAccept(Request(id: "req-0003-abcd"), Now.AddSeconds(200));
        check("replay guard prunes expired ids", !stored!.Contains("req-0001-abcd") && stored.Contains("req-0003-abcd"));
        stored = "garbage|::|req-0005-abcd:notanumber|" + "req-0006-abcd:" + Now.AddSeconds(60).ToUnixTimeSeconds();
        check("replay guard survives corrupt storage", NewGuard().HasSeen("req-0006-abcd", Now) && NewGuard().TryAccept(Request(id: "req-0005-abcd"), Now));
        stored = null;
        var bounded = NewGuard();
        for (var i = 0; i < DialRequestReplayGuard.Capacity + 10; i++) bounded.TryAccept(Request(id: $"req-cap-{i:D4}"), Now);
        check("replay guard storage bounded", stored!.Split('|').Length == DialRequestReplayGuard.Capacity);

        // 3. Dispatch decision used by App.TryApplyPendingExternalLink.
        stored = null;
        var guard = NewGuard();
        ExternalDialDispatchDecision D(ExternalActivation a, DateTimeOffset now, bool accept = true, bool blocked = false) =>
            ExternalDialDispatch.Decide(a, now, blocked, accept, guard);
        var fresh = Activation(request, Now);
        check("dispatch disabled by default flag", D(fresh, Now, accept: false).Kind == ExternalDialDispatchKind.Disabled && !guard.HasSeen(request.RequestId, Now));
        var go = D(fresh, Now.AddSeconds(1));
        check("dispatch keys by request id and carries exp", go is { Kind: ExternalDialDispatchKind.Dispatch } && go.RequestId == DialRequestParser.ActivationId(request) && go.ExpiresAt == request.ExpiresAtUtc);
        check("dispatch replayed id is already processed", D(Activation(request, Now.AddSeconds(2), "activation-2"), Now.AddSeconds(2)).Kind == ExternalDialDispatchKind.AlreadyProcessed);
        check("dispatch expired request dropped", D(Activation(Request(id: "req-0010-abcd", lifetimeSeconds: 20), Now.AddSeconds(5)), Now.AddSeconds(21)).Kind == ExternalDialDispatchKind.Drop);
        check("dispatch queued over 60 s dropped", D(Activation(Request(id: "req-0011-abcd", lifetimeSeconds: 300), Now), Now.AddSeconds(61)).Kind == ExternalDialDispatchKind.Drop);
        check("dispatch blocked dropped without consuming id", D(Activation(Request(id: "req-0012-abcd"), Now), Now, blocked: true).Kind == ExternalDialDispatchKind.Drop && !guard.HasSeen("req-0012-abcd", Now));
        var tel = D(Activation(null, Now, "tel-activation"), Now, accept: false);
        check("dispatch plain tel uses activation id and ignores crm flag", tel is { Kind: ExternalDialDispatchKind.Dispatch, RequestId: "tel-activation", ExpiresAt: null });

        // 4. Context taken from a link is an unverified hint and is never auto-attached on a number match.
        var store = new ContactContextStore(clock);
        var ctx = store.Remember(Request(extra: "&portal=1234567&type=0-1&oid=987654321&name=Jan%20Nov%C3%A1k"));
        check("context label marks link data unverified", ctx.Label.StartsWith("Podle odkazu (neověřeno): ") && ctx.Label.Contains("HubSpot · Jan Novák"));
        store.Resolve("+420000000199");
        var manual = store.Resolve("+420 000 000 101");
        check("context manual entry offers but does not attach", manual is { Match: ContactContextMatch.Single, Candidates.Count: 1 } && store.Current is null);
        check("context manual entry attaches only after choice", store.Choose(manual.Candidates[0]) && store.Current == ctx);

        // 5. Return URL must be the record of the request's own CRM identity, without query or fragment.
        var hubspot = new CrmIdentity("1234567", "0-1", "987654321");
        bool Ret(string url, DialSource source, CrmIdentity? crm) => DialRequestParser.IsAllowedReturnUrl(new Uri(url), source, crm);
        check("return url record path accepted", Ret("https://app.hubspot.com/contacts/1234567/record/0-1/987654321", DialSource.HubSpot, hubspot)
            && Ret("https://app-eu1.hubspot.com/contacts/1234567/contact/55/", DialSource.HubSpot, new CrmIdentity("1234567", "contact", "55"))
            && Ret("https://compass.basetools.cz/clients/4521", DialSource.Compass, new CrmIdentity(null, "client", "4521")));
        foreach (var bad in new[] {
            "https://app.hubspot.com/login?loginRedirectUrl=https://evil.example",
            "https://app.hubspot.com/contacts/1234567/record/0-1/987654321?x=1",
            "https://app.hubspot.com/contacts/1234567/record/0-1/987654321#x",
            "https://app.hubspot.com/contacts/1234567/record/0-1/111",
            "https://app.hubspot.com/contacts/7654321/record/0-1/987654321",
            "https://app.hubspot.com/contacts/1234567/record/0-2/987654321",
            "https://app.hubspot.com/contacts/1234567/record/0-1/987654321/extra" })
            check("return url off-record rejected " + bad, !Ret(bad, DialSource.HubSpot, hubspot));
        check("return url without identity rejected", !Ret("https://app.hubspot.com/contacts/1234567/record/0-1/987654321", DialSource.HubSpot, null));
        var loginRedirect = "sefirah:dial?v=1&id=req-0020-abcd&n=%2B420000000101&src=hubspot&ts=1800000000&exp=1800000120&portal=1&type=0-1&oid=1&ret="
            + Uri.EscapeDataString("https://app.hubspot.com/login?loginRedirectUrl=https://evil.example");
        check("dialrequest login redirect ret rejected", DialRequestParser.Parse(loginRedirect, Now).Error == DialRequestError.BadReturnUrl);

        // 6. The CRM gate is off by default in the production settings service.
        var settings = FindRepoFile("src/Sefirah/Services/Settings/GeneralSettingsService.cs");
        check("AcceptCrmDialRequests defaults to false", settings is not null
            && Regex.IsMatch(File.ReadAllText(settings), @"bool AcceptCrmDialRequests\s*\{\s*get => Get\(false\);"));
    }

    static string? FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
