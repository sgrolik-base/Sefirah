using System.Text.Json;
using Sefirah.Data.Enums;
using Sefirah.Services;

static class CallEventChecks
{
    public static void Run(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 15, 0, TimeSpan.FromHours(1));
        var tracker = new CallEventTracker();

        var ringing = tracker.Observe("c1", CallEventPayload.Ringing, "+420 (739) 017 476", "Jan Novák (Firma s.r.o.)", now)!;
        using (var doc = JsonDocument.Parse(CallEventPayload.ToJson(ringing)))
        {
            var root = doc.RootElement;
            var names = root.EnumerateObject().Select(p => p.Name).ToArray();
            check("call event has exactly the contract fields",
                names.SequenceEqual(["v", "source", "call_id", "type", "direction", "number", "contact_name", "ts"]));
            check("call event field values",
                root.GetProperty("v").GetInt32() == 1 && root.GetProperty("source").GetString() == "sefirah"
                && root.GetProperty("call_id").GetString() == "c1" && root.GetProperty("type").GetString() == "ringing"
                && root.GetProperty("direction").GetString() == "incoming"
                && root.GetProperty("contact_name").GetString() == "Jan Novák (Firma s.r.o.)"
                && root.GetProperty("ts").GetString() == "2026-12-03T10:15:00+01:00");
            check("call event number cleaned to E.164", root.GetProperty("number").GetString() == "+420739017476");
            check("call event under 4 KB", CallEventPayload.ToJson(ringing).Length < 4096);
        }

        check("same type sent once per call", tracker.Observe("c1", CallEventPayload.Ringing, "+420739017476", null, now) is null);
        var active = tracker.Observe("c1", CallEventPayload.Active, null, null, now);
        check("later event keeps direction, number and name",
            active is { Direction: "incoming", Number: "+420739017476", ContactName: "Jan Novák (Firma s.r.o.)" });
        check("ended sent once", tracker.Observe("c1", CallEventPayload.Ended, null, null, now) is not null
            && tracker.Observe("c1", CallEventPayload.Ended, null, null, now) is null);
        check("WasSent reports sent types", tracker.WasSent("c1", CallEventPayload.Active) && !tracker.WasSent("c1", CallEventPayload.Dial));

        var dial = tracker.Observe("c2", CallEventPayload.Dial, "+1 202-555-0123", "+1 202 555 0123", now)!;
        check("dial is outgoing", dial.Direction == "outgoing" && dial.Number == "+12025550123");
        check("number-only name becomes null", dial.ContactName is null);
        using (var doc = JsonDocument.Parse(CallEventPayload.ToJson(dial)))
            check("null contact_name serialized as null", doc.RootElement.GetProperty("contact_name").ValueKind == JsonValueKind.Null);
        check("empty name is null", CallEventPayload.ContactNameOrNull("  ") is null && CallEventPayload.ContactNameOrNull(null) is null);
        check("long name truncated", CallEventPayload.ContactNameOrNull(new string('a', 1000))!.Length == 200);
        check("missing number is empty", CallEventPayload.CleanNumber(null) == "");

        check("status mapping",
            CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Dialing) == "dial"
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Incoming) == "ringing"
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Talking) == "active"
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Ended) == "ended"
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Lost) == "ended"
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Held) is null
            && CallEventPayload.TypeForStatus(CallingPhoneCallStatus.Unknown) is null);

        var keyed = tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing);
        tracker.Observe(keyed, CallEventPayload.Ringing, "+12025550123", null, now);
        check("keyed call reuses id until type repeats", tracker.CallIdForKey("call_dev_123", CallEventPayload.Ended) == keyed);
        var keyedAgain = tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing);
        check("keyed call repeating ringing starts a new call", keyedAgain != keyed);
        tracker.Observe(keyedAgain, CallEventPayload.Ringing, "+12025550123", null, now);
        tracker.Observe(keyedAgain, CallEventPayload.Ended, "+12025550123", null, now);
        check("keyed call after ended gets a new id", tracker.CallIdForKey("call_dev_123", CallEventPayload.Active) != keyedAgain);

        check("default URL allowed", CallEventPayload.IsAllowedUrl(CallEventPayload.DefaultUrl));
        check("localhost URL allowed", CallEventPayload.IsAllowedUrl("http://LOCALHOST:9000/x"));
        foreach (var bad in new[] { "https://127.0.0.1:8787/api/call-event", "http://example.com/api", "http://127.0.0.1.evil.com/",
                     "http://localhost.evil.com/", "http://user@127.0.0.1/", "http://127.0.0.1@evil.com/", "http://192.168.1.5/",
                     "file:///C:/x", "127.0.0.1:8787", "", null })
            check("URL rejected " + (bad ?? "null"), !CallEventPayload.IsAllowedUrl(bad));
    }
}
