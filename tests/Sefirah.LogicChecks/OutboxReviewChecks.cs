// Review fixes for the call outbox and export retention. Synthetic data only (+420 000 000 xxx); temp folders only.
using Sefirah.Data.Models;
using Sefirah.Services.Integrations;

static class OutboxReviewChecks
{
    public static async Task Run(Action<string, bool> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sefirah-outbox-review-" + Guid.NewGuid().ToString("N"));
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

    // Calls start at 2027-01-15; the clock is set well after that so retention cutoffs are past the call start.
    private static CallEvent Ev(long id, long duration = 30) =>
        CallEvent.Create("devA", id, "+420 000 000 201", isOutgoing: true, technicalState: "Outgoing",
            timestampMillis: 1_800_000_000_000, durationSeconds: duration);

    private static ManualClock Clock()
    {
        var clock = new ManualClock();
        clock.AdvanceWithoutTimers(TimeSpan.FromDays(21_000)); // ~2027-07
        return clock;
    }

    private static async Task RunIn(string dir, Action<string, bool> check)
    {
        // Unknown + version bump + reconcile Delivered (by key) must still deliver the newer version.
        {
            var clock = Clock();
            var outbox = new CallOutbox(Path.Combine(dir, "unknown-bump.json"), clock);
            var remote = new RemoteSink();
            await outbox.EnqueueAsync(Ev(1, duration: 0));
            remote.ThrowAfterCommit = true;
            await outbox.ProcessAsync(remote, default);           // committed v1 remotely, outcome Unknown
            remote.ThrowAfterCommit = false;
            await outbox.EnqueueAsync(Ev(1, duration: 65));        // v2 while Unknown
            await outbox.ProcessAsync(remote, default);            // reconcile
            await outbox.ProcessAsync(remote, default);
            check("unknown + bump + reconcile Delivered sends v2 once",
                remote.Records["devA:1"].DurationSeconds == 65 && remote.SendCount == 2 && outbox.Snapshot().Single().State == OutboxState.Done);
            await outbox.ProcessAsync(remote, default);
            check("unknown + bump: no further sends after v2 delivered", remote.SendCount == 2);
        }

        // InFlight on disk (restart) + version bump + reconcile Delivered must still deliver the newer version.
        {
            var clock = Clock();
            var path = Path.Combine(dir, "restart-bump.json");
            var first = new CallOutbox(path, clock);
            await first.EnqueueAsync(Ev(2, duration: 0));
            var remote = new RemoteSink { Block = new TaskCompletionSource() };
            var running = first.ProcessAsync(remote, default);
            await remote.Entered.Task;                              // v1 committed remotely, process "crashes"
            var afterCrash = new CallOutbox(path, clock);
            await afterCrash.EnqueueAsync(Ev(2, duration: 65));
            var remote2 = new RemoteSink();
            remote2.Records["devA:2"] = remote.Records["devA:2"];
            await afterCrash.ProcessAsync(remote2, default);
            await afterCrash.ProcessAsync(remote2, default);
            check("restart + bump + reconcile Delivered sends v2", remote2.Records["devA:2"].DurationSeconds == 65 && remote2.SendCount == 1);
            remote.Block.SetResult();
            await running;
        }

        // Purge then re-import of the identical call must not send it again.
        {
            var clock = Clock();
            var outbox = new CallOutbox(Path.Combine(dir, "purge-reimport.json"), clock);
            var remote = new RemoteSink();
            await outbox.EnqueueAsync(Ev(3));
            await outbox.ProcessAsync(remote, default);
            clock.AdvanceWithoutTimers(TimeSpan.FromDays(31));
            var removed = await outbox.PurgeDoneAsync(30);
            var again = await outbox.EnqueueAsync(Ev(3));
            await outbox.ProcessAsync(remote, default);
            check("purge removes the old Done entry", removed == 1);
            check("re-import after purge is not sent again", again != EnqueueResult.Added && remote.SendCount == 1);
            var reloaded = new CallOutbox(Path.Combine(dir, "purge-reimport.json"), clock);
            await reloaded.EnqueueAsync(Ev(3));
            await reloaded.ProcessAsync(remote, default);
            check("re-import after purge and restart is not sent again", remote.SendCount == 1 && reloaded.Snapshot().Count == 0);
        }

        // Corrupted file: re-enqueued events are reconciled before any send, also after a restart.
        {
            var clock = Clock();
            var path = Path.Combine(dir, "corrupt.json");
            await File.WriteAllTextAsync(path, "{ not json");
            var outbox = new CallOutbox(path, clock);
            await outbox.EnqueueAsync(Ev(4));
            var remote = new RemoteSink();
            remote.Records["devA:4"] = Ev(4);                        // delivered before the file was lost
            await outbox.ProcessAsync(remote, default);
            check("after corruption first step is reconcile, not send", remote.ReconcileCount == 1 && remote.SendCount == 0);
            await outbox.ProcessAsync(remote, default);
            check("after corruption a remotely delivered event is Done without resend", remote.SendCount == 0 && outbox.Snapshot().Single().State == OutboxState.Done);
            var restarted = new CallOutbox(path, clock);
            await restarted.EnqueueAsync(Ev(5));
            var remote2 = new RemoteSink();
            await restarted.ProcessAsync(remote2, default);
            check("after corruption and restart new events still reconcile first", remote2.ReconcileCount == 1 && remote2.SendCount == 0);
            await restarted.ProcessAsync(remote2, default);
            check("after corruption NotFound is sent once on the next pass", remote2.SendCount == 1 && remote2.Records.ContainsKey("devA:5"));
        }

        // Purge keeps Done entries of calls that started inside the window; cutoff makes old re-imports Expired.
        {
            var clock = Clock();
            var outbox = new CallOutbox(Path.Combine(dir, "purge-window.json"), clock);
            var remote = new RemoteSink();
            await outbox.EnqueueAsync(Ev(6));
            await outbox.ProcessAsync(remote, default);
            clock.AdvanceWithoutTimers(TimeSpan.FromDays(31));
            var recentStart = CallEvent.Create("devA", 7, "+420 000 000 202", true, "Outgoing", clock.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds(), 10);
            await outbox.EnqueueAsync(recentStart);
            await outbox.ProcessAsync(remote, default);
            clock.AdvanceWithoutTimers(TimeSpan.FromDays(20));   // now T+51: call 7 started at T+30, cutoff(30) = T+21
            await outbox.PurgeDoneAsync(90);
            check("purge 90 keeps entries inside 90 days", outbox.Snapshot().Count == 2);
            await outbox.PurgeDoneAsync(30);
            check("purge 30 keeps Done of a call started inside the window", outbox.Snapshot().Select(e => e.Event.CallLogId).SequenceEqual([7L]));
            check("re-import of purged old call is Expired", await outbox.EnqueueAsync(Ev(6)) == EnqueueResult.Expired);
            check("never-seen call older than purge cutoff is Expired", await outbox.EnqueueAsync(Ev(8)) == EnqueueResult.Expired && outbox.Snapshot().Count == 1);
            check("unsupported retention purges nothing and does not throw", await outbox.PurgeDoneAsync(int.MaxValue) == 0 && await outbox.PurgeDoneAsync(45) == 0);
        }

        // .bad copies of the outbox follow the retention.
        {
            var clock = Clock();
            var path = Path.Combine(dir, "bad-retention.json");
            var outbox = new CallOutbox(path, clock);
            var oldBad = $"{path}.{clock.GetUtcNow().AddDays(-40):yyyyMMddHHmmss}.bad";
            var newBad = $"{path}.{clock.GetUtcNow().AddDays(-5):yyyyMMddHHmmss}.bad";
            var otherBad = Path.Combine(dir, "other.json.20000101000000.bad");
            foreach (var f in new[] { oldBad, newBad, otherBad })
                await File.WriteAllTextAsync(f, "{ not json");
            await outbox.PurgeDoneAsync(0);
            check("retention 0 keeps .bad copies", File.Exists(oldBad) && File.Exists(newBad));
            await outbox.PurgeDoneAsync(30);
            check("purge deletes .bad copies older than retention", !File.Exists(oldBad) && File.Exists(newBad));
            check("purge leaves other files' .bad copies", File.Exists(otherBad));
        }

        // Locked outbox file: constructor fails soft, nothing is overwritten, the load is retried.
        {
            var clock = Clock();
            var path = Path.Combine(dir, "locked.json");
            var seed = new CallOutbox(path, clock);
            await seed.EnqueueAsync(Ev(9));
            var before = await File.ReadAllTextAsync(path);
            CallOutbox? locked = null;
            Exception? ctorError = null;
            Exception? opError = null;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { locked = new CallOutbox(path, clock); } catch (Exception ex) { ctorError = ex; }
                if (locked is not null)
                    try { await locked.EnqueueAsync(Ev(10)); } catch (Exception ex) { opError = ex; }
            }
            check("locked outbox file: constructor does not throw", ctorError is null && locked?.LoadError == nameof(IOException));
            check("locked outbox file: operation fails instead of overwriting", opError is IOException && await File.ReadAllTextAsync(path) == before && locked!.CorruptBackupPath is null);
            var added = locked is null ? (EnqueueResult?)null : await locked.EnqueueAsync(Ev(10));
            check("unlocked outbox file: load retried and existing entries kept",
                added == EnqueueResult.Added && locked!.LoadError is null && locked.Snapshot().Select(e => e.Event.CallLogId).OrderBy(i => i).SequenceEqual([9L, 10L]));
        }

        RetentionReview(dir, check);
    }

    private static void RetentionReview(string dir, Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        check("retention normalize keeps supported values", Sefirah.Utils.ExportRetention.SupportedDays.All(d => Sefirah.Utils.ExportRetention.Normalize(d) == d));
        check("retention normalize maps unsupported to keep", Sefirah.Utils.ExportRetention.Normalize(45) == 0 && Sefirah.Utils.ExportRetention.Normalize(-1) == 0 && Sefirah.Utils.ExportRetention.Normalize(int.MaxValue) == 0);
        bool huge;
        try { huge = !Sefirah.Utils.ExportRetention.IsExpired(now.AddYears(-50), int.MaxValue, now); } catch { huge = false; }
        check("huge retention value does not throw and keeps", huge);

        var folder = Path.Combine(dir, "export");
        Directory.CreateDirectory(folder);
        string Touch(string name, DateTimeOffset written)
        {
            var p = Path.Combine(folder, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, written.UtcDateTime);
            return p;
        }

        var json = Touch("call-log.json", now.AddDays(-1));
        var csv = Touch("call-log.csv", now.AddDays(-1));
        check("export on: recent export files are kept", Sefirah.Utils.ExportRetention.PurgeExportFiles(folder, 30, now, exportEnabled: true) == 0 && File.Exists(json) && File.Exists(csv));
        check("export off + retention 0: files are kept", Sefirah.Utils.ExportRetention.PurgeExportFiles(folder, 0, now, exportEnabled: false) == 0 && File.Exists(json));
        check("export off + retention: all export files are deleted", Sefirah.Utils.ExportRetention.PurgeExportFiles(folder, 30, now, exportEnabled: false) == 2 && !File.Exists(json) && !File.Exists(csv));

        json = Touch("call-log.json", now.AddDays(-40));
        csv = Touch("call-log.csv", now.AddDays(-40));
        var tmp = Touch("call-log.csv.tmp", now.AddDays(-40));
        Exception? error = null;
        using (new FileStream(csv, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { Sefirah.Utils.ExportRetention.PurgeExportFiles(folder, 30, now); } catch (Exception ex) { error = ex; }
        }
        check("locked export file: error surfaces after the other files are handled", error is IOException && !File.Exists(json) && !File.Exists(tmp) && File.Exists(csv));
    }

    /// <summary>Fake remote store, idempotent on the durable key; reconcile looks up by key only.</summary>
    private sealed class RemoteSink : ICallEventSink
    {
        public Dictionary<string, CallEvent> Records { get; } = [];
        public int SendCount { get; private set; }
        public int ReconcileCount { get; private set; }
        public bool ThrowAfterCommit { get; set; }
        public TaskCompletionSource? Block { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SinkOutcome> SendAsync(CallEvent callEvent, CancellationToken cancellationToken)
        {
            SendCount++;
            Records[callEvent.DurableKey] = callEvent;
            Entered.TrySetResult();
            if (Block is not null) await Block.Task;
            if (ThrowAfterCommit) throw new TimeoutException("synthetic timeout after commit");
            return SinkOutcome.Delivered;
        }

        public Task<SinkOutcome> ReconcileAsync(CallEvent callEvent, CancellationToken cancellationToken)
        {
            ReconcileCount++;
            return Task.FromResult(Records.ContainsKey(callEvent.DurableKey) ? SinkOutcome.Delivered : SinkOutcome.NotFound);
        }
    }
}
