using System.Text.Json;
using Sefirah.Data.Enums;
using Sefirah.Services;

static class CallEventChecks
{
    public static async Task Run(Action<string, bool> check)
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

        var keyed = tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing, now);
        check("keyed call reuses id for the next type", tracker.CallIdForKey("call_dev_123", CallEventPayload.Active, now.AddSeconds(5)) == keyed);
        check("keyed call repeating ringing within 60 s keeps the id",
            tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing, now.AddSeconds(30)) == keyed);
        var afterGap = tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing, now.AddSeconds(91));
        check("keyed call after a gap over 60 s gets a new id", afterGap != keyed);
        check("keyed ended uses the open id", tracker.CallIdForKey("call_dev_123", CallEventPayload.Ended, now.AddSeconds(95)) == afterGap);
        check("keyed ringing after ended gets a new id", tracker.CallIdForKey("call_dev_123", CallEventPayload.Ringing, now.AddSeconds(96)) != afterGap);

        var keys = new CallEventTracker();
        for (var i = 0; i < 1000; i++)
            keys.CallIdForKey("call_dev_" + i, CallEventPayload.Active, now);
        check("open keys capped at 256", keys.OpenKeyCount == 256);
        keys.CallIdForKey("call_dev_new", CallEventPayload.Active, now.AddSeconds(61));
        check("idle open keys expire", keys.OpenKeyCount == 1);

        var dirs = new CallEventTracker();
        check("first-seen ended uses the given direction",
            dirs.Observe("m1", CallEventPayload.Ended, "+12025550123", null, now, CallEventPayload.Incoming)?.Direction == "incoming");
        dirs.Observe("b1", CallEventPayload.Active, null, null, now);
        check("unknown direction learned later",
            dirs.Observe("b1", CallEventPayload.Ended, null, null, now, CallEventPayload.Incoming)?.Direction == "incoming");
        dirs.Observe("b2", CallEventPayload.Dial, null, null, now);
        check("known direction sticks", dirs.Observe("b2", CallEventPayload.Ended, null, null, now, CallEventPayload.Incoming)?.Direction == "outgoing");

        var order = new List<int>();
        var queue = new CallEventQueue(_ => order.Add(-1));
        queue.Enqueue(async () => { await Task.Delay(50); order.Add(1); });
        queue.Enqueue(() => { order.Add(2); return Task.CompletedTask; });
        queue.Enqueue(() => throw new InvalidOperationException());
        queue.Enqueue(async () => { await Task.Yield(); order.Add(3); });
        queue.Complete();
        await queue.Completion;
        check("queue runs items in FIFO order and survives a failure", order.SequenceEqual([1, 2, -1, 3]));

        var dir = Path.Combine(Path.GetTempPath(), "sefirah-logic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var log = Path.Combine(dir, "call-events.jsonl");
            check("rotated path", CallEventLogFile.RotatedPath(log) == Path.Combine(dir, "call-events.1.jsonl"));
            check("rotation only above the limit", !CallEventLogFile.NeedsRotation(10, 10) && CallEventLogFile.NeedsRotation(11, 10));
            check("default limit is 5 MB", CallEventLogFile.MaxBytes == 5 * 1024 * 1024);
            File.WriteAllText(CallEventLogFile.RotatedPath(log), "old\n");
            await CallEventLogFile.AppendLineAsync(log, "aaaaaaaaaa", 11);
            await CallEventLogFile.AppendLineAsync(log, "b", 11);
            check("small file is appended, not rotated", File.ReadAllText(log) == "aaaaaaaaaa\nb\n");
            await CallEventLogFile.AppendLineAsync(log, "c", 11);
            check("large file rotates to .1 and a new file starts",
                File.ReadAllText(log) == "c\n" && File.ReadAllText(CallEventLogFile.RotatedPath(log)) == "aaaaaaaaaa\nb\n");
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        check("default URL allowed", CallEventPayload.IsAllowedUrl(CallEventPayload.DefaultUrl));
        check("localhost URL allowed", CallEventPayload.IsAllowedUrl("http://LOCALHOST:9000/x"));
        foreach (var bad in new[] { "https://127.0.0.1:8787/api/call-event", "http://example.com/api", "http://127.0.0.1.evil.com/",
                     "http://localhost.evil.com/", "http://user@127.0.0.1/", "http://127.0.0.1@evil.com/", "http://192.168.1.5/",
                     "file:///C:/x", "127.0.0.1:8787", "", null })
            check("URL rejected " + (bad ?? "null"), !CallEventPayload.IsAllowedUrl(bad));
    }
}
