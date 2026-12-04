using Sefirah.Data.Models;
using Sefirah.Services;
using Sefirah.Utils;

// DialRequest v1 contract and contact context checks. Synthetic numbers only (+420 000 000 xxx).
static class DialContextChecks
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    const string Ts = "1800000000";
    const string Exp = "1800000120";

    static string Uri(string extra = "", string number = "%2B420000000101", string src = "hubspot", string id = "req-0001-abcd", string v = "1", string ts = Ts, string exp = Exp) =>
        $"sefirah:dial?v={v}&id={id}&n={number}&src={src}&ts={ts}&exp={exp}{extra}";

    const string HubSpotIdentity = "&portal=1234567&type=0-1&oid=987654321";

    public static async Task Run(Action<string, bool> check)
    {
        DialRequestParseResult P(string? raw) => DialRequestParser.Parse(raw, Now);
        bool Rejected(string raw, DialRequestError error) => P(raw) is { Request: null } r && r.Error == error;

        var ok = P(Uri(HubSpotIdentity + "&name=Jan%20Nov%C3%A1k&ret=" + global::System.Uri.EscapeDataString("https://app-eu1.hubspot.com/contacts/1234567/record/0-1/987654321")));
        check("dialrequest valid hubspot request parses", ok.Error == DialRequestError.None && ok.Request is
        {
            RequestId: "req-0001-abcd", Number: "+420000000101", Source: DialSource.HubSpot, DisplayName: "Jan Novák",
            Crm: { PortalId: "1234567", ObjectType: "0-1", ObjectId: "987654321" }
        } && ok.Request.ReturnUrl?.Host == "app-eu1.hubspot.com" && ok.Request.ExpiresAtUtc == Now.AddSeconds(120));
        const string ExtensionFixture = "sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000101&src=hubspot&ts=1800000000&exp=1800000120&portal=1234567&type=0-1&oid=987654321&name=Jan%20Nov%C3%A1k&ret=https%3A%2F%2Fapp-eu1.hubspot.com%2Fcontacts%2F1234567%2Frecord%2F0-1%2F987654321";
        check("dialrequest extension-built fixture accepted", P(ExtensionFixture) is { Error: DialRequestError.None } fx && fx.Request == ok.Request);
        check("dialrequest uri recognised before mirroring", DialRequestParser.IsDialRequestUri(Uri()) && !ExternalLinkParser.IsMirroringUri(new System.Uri(Uri())));
        check("dialrequest slash form is dial-shaped but rejected", DialRequestParser.IsDialRequestUri("sefirah://dial?v=1") && P("sefirah://dial?v=1").Request is null);
        check("mirroring uri is not a dial request", !DialRequestParser.IsDialRequestUri("sefirah://org.example.app") && !DialRequestParser.IsDialRequestUri("sefirah:dialer?x=1"));
        check("dialrequest tel source without identity", P(Uri(src: "tel")) is { Error: DialRequestError.None, Request: { Source: DialSource.Tel, Crm: null } });
        check("dialrequest compass client identity", P(Uri("&type=client&oid=4521&ret=" + global::System.Uri.EscapeDataString("https://compass.basetools.cz/clients/4521"), src: "compass"))
            is { Error: DialRequestError.None, Request: { Source: DialSource.Compass, Crm: { PortalId: null, ObjectType: "client", ObjectId: "4521" } } });

        // F14: page-context sources (Lusha/Apollo): number + optional name only, never a CRM identity or a return URL.
        foreach (var (src, expected) in new[] { ("apollo", DialSource.Apollo), ("lusha", DialSource.Lusha) })
        {
            check("dialrequest " + src + " source with page name parses", P(Uri("&name=Jan%20Nov%C3%A1k", src: src)) is { Error: DialRequestError.None, Request: { Crm: null, ReturnUrl: null, DisplayName: "Jan Novák" } r } && r.Source == expected);
            check("dialrequest " + src + " rejects CRM identity", Rejected(Uri(HubSpotIdentity, src: src), DialRequestError.BadCrmIdentity)
                && Rejected(Uri("&type=client&oid=1", src: src), DialRequestError.BadCrmIdentity));
            foreach (var ret in new[] { "https://app.apollo.io/", "https://dashboard.lusha.com/", "https://app.hubspot.com/contacts/1/record/0-1/2" })
                check("dialrequest " + src + " rejects return url " + ret, Rejected(Uri("&ret=" + global::System.Uri.EscapeDataString(ret), src: src), DialRequestError.BadReturnUrl));
            check("dialrequest " + src + " return url helper always false", !DialRequestParser.IsAllowedReturnUrl(new System.Uri("https://app.apollo.io/"), expected, new CrmIdentity(null, "client", "1")));
        }
        const string ApolloFixture = "sefirah:dial?v=1&id=req-0001-abcd&n=%2B420000000101&src=apollo&ts=1800000000&exp=1800000120&name=Jana%20Testov%C3%A1";
        check("dialrequest extension-built apollo fixture accepted", P(ApolloFixture) is { Error: DialRequestError.None, Request: { Source: DialSource.Apollo, DisplayName: "Jana Testová", Crm: null } });

        // Contract rejections
        check("dialrequest null rejected", P(null).Error == DialRequestError.NotDialRequest);
        foreach (var v in new[] { "2", "0", "1.0", "", "01" }) check("dialrequest bad version " + v, Rejected(Uri(v: v), DialRequestError.BadVersion));
        check("dialrequest missing version", Rejected("sefirah:dial?id=req-0001-abcd&n=%2B420000000101&src=hubspot&ts=" + Ts + "&exp=" + Exp, DialRequestError.BadVersion));
        check("dialrequest oversize payload", Rejected(Uri("&name=" + new string('a', 2100)), DialRequestError.TooLarge));
        foreach (var src in new[] { "zoominfo", "Lusha", "HubSpot", "", "hubspot%00", "javascript" }) check("dialrequest unknown source " + src, Rejected(Uri(src: src), DialRequestError.UnknownSource));
        check("dialrequest expired", Rejected(Uri(ts: "1799999000", exp: "1799999100"), DialRequestError.Expired));
        check("dialrequest expiry exactly now is expired", Rejected(Uri(ts: "1799999990", exp: "1800000000"), DialRequestError.Expired));
        check("dialrequest lifetime over 5 minutes rejected", Rejected(Uri(exp: "1800000400"), DialRequestError.BadTimestamps));
        check("dialrequest created far in future rejected", Rejected(Uri(ts: "1800000300", exp: "1800000360"), DialRequestError.BadTimestamps));
        check("dialrequest expiry before creation rejected", Rejected(Uri(ts: "1800000010", exp: "1800000005"), DialRequestError.BadTimestamps));
        foreach (var t in new[] { "-1", "1e9", "18000000000000000000000", " 1800000000" }) check("dialrequest malformed timestamp " + t, Rejected(Uri(ts: t), DialRequestError.BadTimestamps));
        foreach (var id in new[] { "short", "has space", "a%2Fb-c-d-e", new string('x', 65), "" }) check("dialrequest bad id " + id.Length, Rejected(Uri(id: id), DialRequestError.BadRequestId));
        check("dialrequest duplicate parameter", Rejected(Uri("&n=%2B420000000102"), DialRequestError.DuplicateParameter));
        check("dialrequest unknown parameter", Rejected(Uri("&trusted=1"), DialRequestError.UnknownParameter));
        check("dialrequest empty pair malformed", Rejected(Uri("&&portal=1"), DialRequestError.Malformed));
        check("dialrequest fragment malformed", Rejected(Uri() + "#x", DialRequestError.Malformed));

        // Number edge cases: unicode digits, USSD, percent encoding
        foreach (var n in new[] { "*%23100%23", "%2A123%23", "%23%23002%23", "123%23", "%D9%A3%D9%A4%D9%A5%D9%A6", "%EF%BC%91%EF%BC%92%EF%BC%93%EF%BC%94", "%2B420%ZZ000", "%2B420000000101%0A", "%2B420000000101%2C%2B420000000102", "420000000101%3Bext%3D1", "12", "%2B44%20(0)%2020%207946%200123", "call%20me%20at%20420000000101", "%252B420000000101", "" })
            check("dialrequest bad number " + n, Rejected(Uri(number: n), DialRequestError.BadNumber));
        check("dialrequest formatted number normalised", P(Uri(number: "%2B420%20000%20000%20101")).Request?.Number == "+420000000101");
        check("dialrequest raw plus at start kept", P(Uri(number: "+420000000101")).Request?.Number == "+420000000101");

        // CRM identity
        foreach (var extra in new[] { "&portal=12a&type=0-1&oid=1", "&portal=1234567&type=0-1", "&portal=1234567&oid=1", "&portal=1234567&type=ticket&oid=1", "&portal=1234567&type=0-1&oid=-5", "&portal=1234567&type=0-1&oid=" + new string('9', 21), "&type=0-1&oid=1", "&portal=1234567&type=client&oid=1", "&portal=1234567&type=0-1&oid=1%20" })
            check("dialrequest malformed hubspot identity " + extra, Rejected(Uri(extra), DialRequestError.BadCrmIdentity));
        check("dialrequest compass rejects hubspot type", Rejected(Uri("&type=0-1&oid=1", src: "compass"), DialRequestError.BadCrmIdentity));
        check("dialrequest tel rejects identity", Rejected(Uri(HubSpotIdentity, src: "tel"), DialRequestError.BadCrmIdentity));

        // Display name
        check("dialrequest display name bidi override rejected", Rejected(Uri("&name=Jan%E2%80%AEevil"), DialRequestError.BadDisplayName));
        check("dialrequest display name control rejected", Rejected(Uri("&name=Jan%0ANovak"), DialRequestError.BadDisplayName));
        check("dialrequest display name invalid escape rejected", Rejected(Uri("&name=Jan%ZZ"), DialRequestError.BadDisplayName));
        check("dialrequest display name too long rejected", Rejected(Uri("&name=" + new string('a', 81)), DialRequestError.BadDisplayName));

        // Return URL allowlist
        foreach (var bad in new[] { "http://app.hubspot.com/x", "https://evil.example/x", "https://app.hubspot.com.evil.example/x", "https://user@app.hubspot.com/x", "https://app.hubspot.com:8443/x", "javascript:alert(1)", "https://compass.basetools.cz/clients/1", "/relative", "https://app.hubspot.com\\@evil.example/" })
            check("dialrequest return url rejected " + bad, Rejected(Uri(HubSpotIdentity + "&ret=" + global::System.Uri.EscapeDataString(bad)), DialRequestError.BadReturnUrl));
        check("dialrequest tel source rejects return url", Rejected(Uri("&ret=" + global::System.Uri.EscapeDataString("https://app.hubspot.com/x"), src: "tel"), DialRequestError.BadReturnUrl));
        var record = new CrmIdentity("1", "0-1", "2");
        check("return url allowlist helper", DialRequestParser.IsAllowedReturnUrl(new System.Uri("https://app.hubspot.com/contacts/1/record/0-1/2"), DialSource.HubSpot, record)
            && !DialRequestParser.IsAllowedReturnUrl(new System.Uri("https://app.hubspot.com/contacts/1/record/0-1/2"), DialSource.Compass, record)
            && !DialRequestParser.IsAllowedReturnUrl(null, DialSource.HubSpot, record));

        // Replayed requestId does not dial twice (integration with ExternalDialCoordinator)
        var calls = 0;
        var coordinator = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { calls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        var first = P(Uri()).Request!;
        var replay = P(Uri()).Request!;
        var accepted = coordinator.Request(DialRequestParser.ActivationId(first), first.Number, "A", "T", true, true);
        await Task.Yield();
        var replayed = coordinator.Request(DialRequestParser.ActivationId(replay), replay.Number, "A", "T", true, true);
        check("dialrequest replayed id does not dial twice", accepted && !replayed && calls == 1);
        check("dialrequest activation id differs per request", DialRequestParser.ActivationId(first) != DialRequestParser.ActivationId(P(Uri(id: "req-0002-abcd")).Request!));

        // Contact context store
        var clock = new ManualClock();
        clock.AdvanceWithoutTimers(Now - DateTimeOffset.UnixEpoch);
        var store = new ContactContextStore(clock);
        check("context empty store gives number only", store.Resolve("+420000000101").Match == ContactContextMatch.None && store.Current is null);
        var ctx = store.Remember(ok.Request!);
        check("context remembered request is current", store.Current == ctx && ctx.Label.Contains("HubSpot") && ctx.Label.Contains("Jan Novák"));
        check("context formatted number finds context as candidate", store.Resolve("+420 000 000 101") is { Match: ContactContextMatch.Single } single && single.Candidates[0] == ctx && store.Current is null);
        check("context lost for other number gives number only", store.Resolve("+420000000199").Match == ContactContextMatch.None && store.Current is null);
        var other = store.Remember(P(Uri("&portal=1234567&type=0-2&oid=555&name=Firma%20s.r.o.", id: "req-0003-abcd")).Request!);
        var resolution = store.Resolve("+420000000101");
        check("context multiple matches need user choice", resolution.Match == ContactContextMatch.Multiple && resolution.Candidates.Count == 2 && store.Current is null);
        check("context user picks candidate", store.Choose(ctx) && store.Current == ctx);
        check("context cannot choose foreign context", !store.Choose(ctx with { RequestId = "forged-0001" }) && store.Current == ctx);
        store.Remember(P(Uri("&portal=1234567&type=0-2&oid=555&name=Firma%20s.r.o.", id: "req-0004-abcd")).Request!);
        check("context same identity again is not a new candidate", store.Resolve("+420000000101").Candidates.Count == 2);
        check("context open url only allowlisted", store.GetOpenUrl(ctx)?.Host == "app-eu1.hubspot.com"
            && store.GetOpenUrl(ctx with { ReturnUrl = new System.Uri("https://evil.example/") }) is null
            && store.GetOpenUrl(other) is null);
        clock.AdvanceWithoutTimers(TimeSpan.FromHours(9));
        check("context expires after retention", store.Resolve("+420000000101").Match == ContactContextMatch.None);
        store.Remember(first);
        store.Clear();
        check("context clear forgets everything", store.Current is null && store.Resolve(first.Number).Match == ContactContextMatch.None);
        var capped = new ContactContextStore(clock);
        for (var i = 0; i < ContactContextStore.Capacity + 5; i++)
            capped.Remember(P(Uri($"&portal=1&type=0-1&oid={i + 1}", id: $"req-cap-{i:D4}")).Request! with { CreatedAtUtc = Now, ExpiresAtUtc = Now.AddSeconds(60) });
        check("context store bounded", capped.Count == ContactContextStore.Capacity);
        var page = new ContactContextStore(clock).Remember(P(Uri("&name=Jana%20Testov%C3%A1", src: "lusha", id: "req-0005-abcd")).Request!);
        check("context lusha label says unverified page source", page.Label == "Podle odkazu (neověřeno): Lusha (stránka) · Jana Testová");
        check("context apollo label", new ContactContextStore(clock).Remember(P(Uri(src: "apollo", id: "req-0006-abcd")).Request!).Label == "Podle odkazu (neověřeno): Apollo (stránka) · bez jména");
        check("context lusha has no open url", new ContactContextStore(clock).GetOpenUrl(page) is null);
    }
}
