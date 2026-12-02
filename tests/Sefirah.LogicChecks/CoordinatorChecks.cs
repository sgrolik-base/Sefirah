using Sefirah.Data.Models;
using Sefirah.Services;

static class CoordinatorChecks
{
    public static async Task Run(Action<string, bool> check)
    {
        var queueClock = new ManualClock();
        var queueCalls = 0;
        var queued = new ExternalDialCoordinator(queueClock, (_, _, _, _) => { queueCalls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        queued.Request("queued", "123", "device", "transport", true, false, TimeSpan.FromSeconds(55));
        queueClock.Advance(TimeSpan.FromSeconds(5));
        await Task.Yield();
        queued.DeviceReady("device", "transport");
        check("queue delay counts against call expiry", queueCalls == 0 && queued.Status == ExternalDialStatus.Expired);
        var clock = new ManualClock();
        int calls = 0;
        var coordinator = new ExternalDialCoordinator(clock, (_, _, _, _) => { calls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        coordinator.Request("a", "123", "device", "transport", false, false);
        check("auto off prefills without dialing", calls == 0 && coordinator.Status == ExternalDialStatus.Prefilled);
        coordinator.Request("b", "123", "device", "transport", true, false);
        check("awaiting device is visible", coordinator.Status == ExternalDialStatus.AwaitingDevice);
        coordinator.NumberEdited();
        coordinator.DeviceReady("device", "transport");
        check("editing cancels pending dial", calls == 0 && coordinator.Status == ExternalDialStatus.Cancelled);
        coordinator.Request("c", "123", "device", "transport", true, false);
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Yield();
        check("expires without reconnect", coordinator.Status == ExternalDialStatus.Expired);
        coordinator.DeviceReady("device", "transport");
        check("expired request cannot dial", calls == 0);
        coordinator.Request("d", "123", "device", "transport", true, false);
        coordinator.DeviceChanged("other");
        coordinator.DeviceReady("device", "transport");
        check("device switch cancels waiting request", calls == 0 && coordinator.Status == ExternalDialStatus.Cancelled);
        coordinator.Request("late", "123", "device", "transport", true, false);
        clock.AdvanceWithoutTimers(TimeSpan.FromSeconds(60));
        coordinator.DeviceReady("device", "transport");
        check("late ready cannot beat timer callback", calls == 0 && coordinator.Status == ExternalDialStatus.Expired);
        coordinator.Request("e", "123", "device", "transport", true, true);
        coordinator.DeviceReady("device", "transport");
        coordinator.Request("e", "123", "device", "transport", true, true);
        check("duplicate request and ready do not redial", calls == 1);
        var gate = new TaskCompletionSource<DialResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int overlapCalls = 0;
        var overlap = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { overlapCalls++; return gate.Task; });
        overlap.Request("first", "123", "device", "one", true, true);
        var replaced = overlap.Request("second", "456", "device", "one", true, true);
        overlap.DeviceReady("device", "one");
        check("overlapping request rejected while submitting", !replaced && overlapCalls == 1 && overlap.Status == ExternalDialStatus.Submitting);
        gate.SetResult(new DialResult(DialOutcome.Submitted, "submitted"));
        await Task.Delay(10);
        check("old completion cannot submit replacement", overlapCalls == 1 && overlap.Status == ExternalDialStatus.Submitted);
        var unknownCalls = 0;
        var unknown = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { unknownCalls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        unknown.Request("unknown", "123", null, null, true, false);
        unknown.DeviceChanged("A");
        unknown.DeviceChanged("B");
        unknown.DeviceReady("B", "T");
        check("unknown device pins first observed and rejects switch", unknownCalls == 0 && unknown.Status == ExternalDialStatus.Cancelled);
        var coldCalls = 0;
        var cold = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { coldCalls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        cold.Request("cold", "123", null, null, true, false);
        cold.DeviceChanged("A");
        cold.DeviceReady("A", "T");
        check("unknown device permits first phone ready", coldCalls == 1 && cold.Status == ExternalDialStatus.Submitted);
        var inflightGate = new TaskCompletionSource<DialResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => inflightGate.Task);
        inflight.Request("flight", "123", "A", "T", true, true);
        inflight.DeviceChanged("B");
        inflight.DeviceChanged("A");
        inflightGate.SetResult(new DialResult(DialOutcome.Submitted, "submitted"));
        await Task.Delay(10);
        check("inflight device change attributes outcome to previous phone", inflight.Status == ExternalDialStatus.Submitted && inflight.Result?.Message.Contains("previous phone") == true);
        var warmCalls = 0;
        var warm = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { warmCalls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        var activationStore = new PendingExternalActivation();
        foreach (var rejected in new[] { "tel:bad", "sms://123" })
        {
            warm.Request(rejected, "123", "A", "T", true, false);
            activationStore.Replace(null, true);
            warm.RejectActivation(activationStore.Take()!);
            warm.DeviceReady("A", "T");
        }
        check("rejected warm tel and sms disarm previous waiting request", warmCalls == 0 && warm.Status.ToString() == "Rejected");
        var after = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")));
        after.Request("after", "123", "A", "T", true, true);
        after.DeviceChanged("B");
        after.DeviceChanged("A");
        check("completed result remains attributed after device switch away and back", after.Result?.Message.Contains("previous phone") == true);
        var unknownCompleted = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")));
        unknownCompleted.Request("unknown-completed", "123", null, null, true, false);
        unknownCompleted.DeviceChanged("A");
        unknownCompleted.DeviceReady("A", "T");
        unknownCompleted.DeviceChanged("B");
        check("initially unknown submitted phone remains attributed after switch", unknownCompleted.Status == ExternalDialStatus.Submitted && unknownCompleted.Result?.Message.Contains("previous phone") == true);
        var submittingGate = new TaskCompletionSource<DialResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitting = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => submittingGate.Task);
        submitting.Request("inflight-reject", "123", "A", "T", true, true);
        activationStore.Replace(null, true);
        submitting.RejectActivation(activationStore.Take()!);
        submittingGate.SetResult(new DialResult(DialOutcome.Submitted, "submitted"));
        await Task.Delay(10);
        check("rejected activation preserves in flight submission truth", submitting.Status == ExternalDialStatus.Submitted && submitting.Result?.Message.Contains("rejected") == true);
        var switcher = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { overlapCalls++; return Task.FromResult(new DialResult(DialOutcome.Submitted, "submitted")); });
        switcher.Request("transport", "123", "device", "one", true, false);
        switcher.DeviceReady("device", "two");
        check("transport switch cancels pending request", overlapCalls == 1 && switcher.Status == ExternalDialStatus.Cancelled);
        switcher.Request("edit", "123", "device", "one", true, false);
        switcher.NumberEdited();
        switcher.NumberEdited();
        switcher.DeviceReady("device", "one");
        check("edit away and back does not restore request", overlapCalls == 1 && switcher.Status == ExternalDialStatus.Cancelled);
        switcher.Request("cancel", "123", "device", "one", true, false);
        switcher.Cancel();
        switcher.DeviceReady("device", "one");
        check("explicit cancel blocks reconnect dial", overlapCalls == 1 && switcher.Status == ExternalDialStatus.Cancelled);
    }
}

sealed class ManualClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    private readonly List<ManualTimer> timers = [];
    public override DateTimeOffset GetUtcNow() => now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }
    public override long GetTimestamp() => now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void AdvanceWithoutTimers(TimeSpan amount) => now += amount;
    public void Advance(TimeSpan amount)
    {
        now += amount;
        foreach (var timer in timers.ToArray()) timer.Fire(now);
    }
    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private DateTimeOffset due = DateTimeOffset.MaxValue;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            due = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock.now + dueTime;
            return true;
        }
        public void Fire(DateTimeOffset now)
        {
            if (now < due) return;
            due = DateTimeOffset.MaxValue;
            callback(state);
        }
        public void Dispose() => due = DateTimeOffset.MaxValue;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
