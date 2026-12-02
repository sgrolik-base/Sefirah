// Synthetic data only (+420 000 000 xxx); no real sink, CRM or network is touched.
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;

static class CallOutboxChecks
{
    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-outbox-checks-" + Guid.NewGuid().ToString("N"));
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

    private static CallEvent Ev(string device, long id, long duration = 30, string number = "+420 000 000 101", long startMillis = 1_800_000_000_000) =>
        CallEvent.Create(device, id, number, isOutgoing: true, technicalState: "Outgoing",
            timestampMillis: startMillis, durationSeconds: duration);

    private static async Task RunIn(string dir, Action<string, bool> check)
    {
        // identity and normalization
        var ev = Ev("devA", 7);
        check("call event key is device + call id", ev.DurableKey == "devA:7" && ev.EventVersion == 1);
        check("call event number normalized", ev.Number == "+420000000101");
        check("call event start is UTC", ev.StartUtc.Offset == TimeSpan.Zero && ev.StartUtc.ToUnixTimeMilliseconds() == 1_800_000_000_000);
        check("call event keeps technical state only", ev.TechnicalState == "Outgoing" && ev.Direction == CallDirection.Outgoing);

        var clock = new ManualClock();
        clock.AdvanceWithoutTimers(TimeSpan.FromDays(20_000));

        // repeated import does not duplicate
        var path1 = Path.Combine(dir, "repeat.json");
        var outbox = new CallOutbox(path1, clock);
        var r1 = await outbox.EnqueueAsync(Ev("devA", 7));
        var r2 = await outbox.EnqueueAsync(Ev("devA", 7));
        check("repeated import is unchanged", r1 == EnqueueResult.Added && r2 == EnqueueResult.Unchanged && outbox.Snapshot().Count == 1);
        var reloaded = new CallOutbox(path1, clock);
        await reloaded.EnqueueAsync(Ev("devA", 7));
        check("repeated import after reload is unchanged", reloaded.Snapshot().Count == 1 && reloaded.Snapshot()[0].Event.EventVersion == 1);
        check("atomic write leaves no temp file", File.Exists(path1) && !File.Exists(path1 + ".tmp"));

        // two devices same call id
        var path2 = Path.Combine(dir, "devices.json");
        var two = new CallOutbox(path2, clock);
        await two.EnqueueAsync(Ev("devA", 42));
        await two.EnqueueAsync(Ev("devB", 42));
        check("same call id on two devices stays two events", two.Snapshot().Select(e => e.Event.DurableKey).OrderBy(k => k).SequenceEqual(["devA:42", "devB:42"]));

        // updated duration -> version bump, Done goes back to Pending, sink sees new version
        var path3 = Path.Combine(dir, "duration.json");
        var dur = new CallOutbox(path3, clock);
        var sink = new FakeSink();
        await dur.EnqueueAsync(Ev("devA", 9, duration: 0));
        await dur.ProcessAsync(sink, default);
        check("delivered event is Done", dur.Snapshot()[0].State == OutboxState.Done && sink.Sent.Count == 1);
        var bumped = await dur.EnqueueAsync(Ev("devA", 9, duration: 65));
        var entry = dur.Snapshot().Single();
        check("updated duration bumps version", bumped == EnqueueResult.VersionBumped && entry.Event.EventVersion == 2 && entry.Event.DurationSeconds == 65);
        check("updated Done event is Pending again", entry.State == OutboxState.Pending);
        await dur.ProcessAsync(sink, default);
        check("sink receives bumped version once", sink.Sent.Count == 2 && sink.Sent[1].EventVersion == 2 && dur.Snapshot()[0].State == OutboxState.Done);
        await dur.ProcessAsync(sink, default);
        check("Done event is not resent", sink.Sent.Count == 2);

        // restart mid-processing: InFlight on disk becomes Unknown, never blindly resent
        var path4 = Path.Combine(dir, "restart.json");
        var first = new CallOutbox(path4, clock);
        await first.EnqueueAsync(Ev("devA", 11));
        var blocking = new FakeSink { Block = new TaskCompletionSource<SinkOutcome>() };
        var running = first.ProcessAsync(blocking, default);
        await blocking.Entered.Task;
        var afterCrash = new CallOutbox(path4, clock);
        check("restart turns InFlight into Unknown", afterCrash.Snapshot().Single().State == OutboxState.Unknown);
        var counting = new FakeSink { ReconcileResult = SinkOutcome.Unknown };
        await afterCrash.ProcessAsync(counting, default);
        check("Unknown is reconciled, not resent", counting.Sent.Count == 0 && counting.Reconciled.Count == 1 && afterCrash.Snapshot().Single().State == OutboxState.Unknown);
        counting.ReconcileResult = SinkOutcome.Delivered;
        await afterCrash.ProcessAsync(counting, default);
        check("reconciled delivery is Done without resend", counting.Sent.Count == 0 && afterCrash.Snapshot().Single().State == OutboxState.Done);
        blocking.Block.SetResult(SinkOutcome.Delivered);
        await running;

        var path5 = Path.Combine(dir, "notfound.json");
        var nf = new CallOutbox(path5, clock);
        await nf.EnqueueAsync(Ev("devA", 12));
        await nf.ProcessAsync(new FakeSink { SendThrows = true }, default);
        check("exception during send is Unknown", nf.Snapshot().Single().State == OutboxState.Unknown);
        var notFound = new FakeSink { ReconcileResult = SinkOutcome.NotFound };
        await nf.ProcessAsync(notFound, default);
        check("reconcile NotFound returns to Pending without same-pass resend", notFound.Sent.Count == 0 && nf.Snapshot().Single().State == OutboxState.Pending);
        await nf.ProcessAsync(notFound, default);
        check("Pending after NotFound is sent on next pass", notFound.Sent.Count == 1);

        var path6 = Path.Combine(dir, "rejected.json");
        var rej = new CallOutbox(path6, clock);
        await rej.EnqueueAsync(Ev("devA", 13));
        var rejecting = new FakeSink { SendResult = SinkOutcome.Rejected };
        await rej.ProcessAsync(rejecting, default);
        await rej.ProcessAsync(rejecting, default);
        check("rejected is Failed and not retried automatically", rej.Snapshot().Single().State == OutboxState.Failed && rejecting.Sent.Count == 1);

        // corrupted file: keep a .bad copy, never silently drop
        var path7 = Path.Combine(dir, "corrupt.json");
        await File.WriteAllTextAsync(path7, "{ not json");
        var corrupt = new CallOutbox(path7, clock);
        check("corrupted outbox starts empty", corrupt.Snapshot().Count == 0);
        check("corrupted outbox keeps .bad copy", corrupt.CorruptBackupPath is { } bad && bad.EndsWith(".bad", StringComparison.Ordinal) && File.ReadAllText(bad) == "{ not json");
        await corrupt.EnqueueAsync(Ev("devA", 14));
        check("outbox usable after corruption", new CallOutbox(path7, clock).Snapshot().Count == 1);

        // Done retention purge boundaries
        var path8 = Path.Combine(dir, "purge.json");
        var purge = new CallOutbox(path8, clock);
        var ok = new FakeSink();
        const long oldStart = 1_700_000_000_000;            // calls started before the purge cutoff
        await purge.EnqueueAsync(Ev("devA", 20, startMillis: oldStart));
        await purge.ProcessAsync(ok, default);              // Done at T
        clock.AdvanceWithoutTimers(TimeSpan.FromDays(1));
        await purge.EnqueueAsync(Ev("devA", 21, startMillis: oldStart));
        await purge.ProcessAsync(ok, default);              // Done at T+1d
        await purge.EnqueueAsync(Ev("devA", 22, startMillis: oldStart)); // Pending
        await purge.EnqueueAsync(Ev("devA", 23, startMillis: oldStart));
        await purge.ProcessAsync(new FakeSink { SendThrows = true }, default); // 22, 23 Unknown
        clock.AdvanceWithoutTimers(TimeSpan.FromDays(30)); // now = T+31d
        check("retention 0 keeps everything", await purge.PurgeDoneAsync(0) == 0 && purge.Snapshot().Count == 4);
        var removed = await purge.PurgeDoneAsync(30);
        var keys = purge.Snapshot().Select(e => e.Event.DurableKey).OrderBy(k => k).ToList();
        check("purge removes only Done older than retention", removed == 1 && keys.SequenceEqual(["devA:21", "devA:22", "devA:23"]));
        check("purge never removes unresolved entries", purge.Snapshot().Count(e => e.State == OutboxState.Unknown) == 2);
        check("purge is persisted", new CallOutbox(path8, clock).Snapshot().Count == 3);
    }

    private sealed class FakeSink : ICallEventSink
    {
        public List<CallEvent> Sent { get; } = [];
        public List<CallEvent> Reconciled { get; } = [];
        public SinkOutcome SendResult { get; set; } = SinkOutcome.Delivered;
        public SinkOutcome ReconcileResult { get; set; } = SinkOutcome.Delivered;
        public bool SendThrows { get; set; }
        public TaskCompletionSource<SinkOutcome>? Block { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SinkOutcome> SendAsync(CallEvent callEvent, CancellationToken cancellationToken)
        {
            Sent.Add(callEvent);
            Entered.TrySetResult();
            if (SendThrows) throw new TimeoutException("synthetic timeout");
            return Block is null ? SendResult : await Block.Task;
        }

        public Task<SinkOutcome> ReconcileAsync(CallEvent callEvent, CancellationToken cancellationToken)
        {
            Reconciled.Add(callEvent);
            return Task.FromResult(ReconcileResult);
        }
    }
}
