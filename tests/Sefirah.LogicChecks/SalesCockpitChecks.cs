using Sefirah.Data.Enums;
using Sefirah.Utils;

static class SalesCockpitChecks
{
    public static void Run(Action<string, bool> check)
    {
        check("cockpit page from default URL", SalesCockpit.PageUri("http://127.0.0.1:8787/api/call-event")?.AbsoluteUri == "http://127.0.0.1:8787/cockpit");
        check("cockpit page keeps localhost and port", SalesCockpit.PageUri("http://localhost:9000/x?y=1#z")?.AbsoluteUri == "http://localhost:9000/cockpit");
        check("cockpit page default port", SalesCockpit.PageUri("http://127.0.0.1/api/call-event")?.AbsoluteUri == "http://127.0.0.1/cockpit");
        foreach (var bad in new[] { "https://127.0.0.1:8787/api/call-event", "http://example.com/api", "http://127.0.0.1.evil.com/",
                     "http://user@127.0.0.1/", "http://192.168.1.5:8787/", "file:///C:/x", "", null })
            check("cockpit page rejected for " + (bad ?? "null"), SalesCockpit.PageUri(bad) is null);

        var embedPage = new Uri("http://127.0.0.1:8787/cockpit");
        check("embed URL dark + accent", SalesCockpit.EmbedUri(embedPage, dark: true, 0xDB, 0x9E, 0xE5).AbsoluteUri
            == "http://127.0.0.1:8787/cockpit?host=sefirah&theme=dark&accent=DB9EE5");
        check("embed URL light pads hex", SalesCockpit.EmbedUri(embedPage, dark: false, 0x00, 0x5F, 0x0A).AbsoluteUri
            == "http://127.0.0.1:8787/cockpit?host=sefirah&theme=light&accent=005F0A");
        check("embed URL stays same origin", SalesCockpit.Classify(SalesCockpit.EmbedUri(embedPage, true, 1, 2, 3).AbsoluteUri, embedPage) == CockpitLinkAction.Allow);

        var page = new Uri("http://127.0.0.1:8787/cockpit");
        check("same origin stays", SalesCockpit.Classify("http://127.0.0.1:8787/cockpit?slug=abc", page) == CockpitLinkAction.Allow);
        check("same origin new window goes to browser", SalesCockpit.Classify("http://127.0.0.1:8787/x", page, newWindow: true) == CockpitLinkAction.Browser);
        check("https link goes to browser", SalesCockpit.Classify("https://app.hubspot.com/contacts/1", page) == CockpitLinkAction.Browser);
        check("https new window goes to browser", SalesCockpit.Classify("https://mail.google.com/", page, newWindow: true) == CockpitLinkAction.Browser);
        check("other port goes to browser", SalesCockpit.Classify("http://127.0.0.1:9999/cockpit", page) == CockpitLinkAction.Browser);
        check("localhost is another origin", SalesCockpit.Classify("http://localhost:8787/cockpit", page) == CockpitLinkAction.Browser);
        check("userinfo trick goes to browser", SalesCockpit.Classify("http://127.0.0.1:8787@evil.com/", page) == CockpitLinkAction.Browser);
        check("tel routed to Sefirah", SalesCockpit.Classify("tel:+420739017476", page) == CockpitLinkAction.Telephony);
        check("TEL with spaces routed to Sefirah", SalesCockpit.Classify("TEL:+420 739 017 476", page) == CockpitLinkAction.Telephony);
        check("sms routed to Sefirah", SalesCockpit.Classify("sms:+420739017476", page, newWindow: true) == CockpitLinkAction.Telephony);
        check("smsto routed to Sefirah", SalesCockpit.Classify("smsto:123456", page) == CockpitLinkAction.Telephony);
        foreach (var bad in new[] { "javascript:alert(1)", "file:///C:/Windows/notepad.exe", "about:blank", "data:text/html,x", "mailto:a@b.cz", "ms-settings:", "", null })
            check("blocked " + (bad ?? "null"), SalesCockpit.Classify(bad, page) == CockpitLinkAction.Block);

        var gate = new SalesAutoSwitchGate();
        check("incoming switches", gate.ShouldSwitch(true, "call-1", CallingPhoneCallStatus.Incoming));
        check("same call switches once", !gate.ShouldSwitch(true, "call-1", CallingPhoneCallStatus.Incoming)
            && !gate.ShouldSwitch(true, "call-1", CallingPhoneCallStatus.Dialing));
        check("dialing switches", gate.ShouldSwitch(true, "call-2", CallingPhoneCallStatus.Dialing));
        check("talking does not switch", !gate.ShouldSwitch(true, "call-3", CallingPhoneCallStatus.Talking)
            && !gate.ShouldSwitch(true, "call-3", CallingPhoneCallStatus.Ended));
        check("call seen only in talking can still switch when ringing", gate.ShouldSwitch(true, "call-3", CallingPhoneCallStatus.Incoming));
        check("disabled never switches", !gate.ShouldSwitch(false, "call-4", CallingPhoneCallStatus.Incoming)
            && gate.ShouldSwitch(true, "call-4", CallingPhoneCallStatus.Incoming));
        check("empty key never switches", !gate.ShouldSwitch(true, "", CallingPhoneCallStatus.Incoming) && !gate.ShouldSwitch(true, null, CallingPhoneCallStatus.Incoming));
        gate.Forget("call-1");
        check("forgotten key switches again", gate.ShouldSwitch(true, "call-1", CallingPhoneCallStatus.Incoming));
        for (var i = 0; i < 100; i++)
            gate.ShouldSwitch(true, "bulk-" + i, CallingPhoneCallStatus.Incoming);
        check("old keys are trimmed", gate.ShouldSwitch(true, "call-2", CallingPhoneCallStatus.Dialing));

        var t0 = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var timed = new SalesAutoSwitchGate();
        check("declined call: first ring switches", timed.ShouldSwitch(true, "app_d_+420111", CallingPhoneCallStatus.Incoming, t0));
        check("declined call: same key within 60 s does not switch", !timed.ShouldSwitch(true, "app_d_+420111", CallingPhoneCallStatus.Incoming, t0.AddSeconds(59)));
        check("declined call: next call after 60 s switches again", timed.ShouldSwitch(true, "app_d_+420111", CallingPhoneCallStatus.Incoming, t0.AddSeconds(120)));
        timed.Forget("app_d_+420111");
        check("ringing, missed, ringing again switches", timed.ShouldSwitch(true, "app_d_+420111", CallingPhoneCallStatus.Incoming, t0.AddSeconds(121)));
        for (var i = 0; i < 63; i++)
            timed.ShouldSwitch(true, "fill-" + i, CallingPhoneCallStatus.Incoming, t0.AddSeconds(122));
        check("forgotten and re-added key is not trimmed early", !timed.ShouldSwitch(true, "app_d_+420111", CallingPhoneCallStatus.Incoming, t0.AddSeconds(123)));
    }
}
