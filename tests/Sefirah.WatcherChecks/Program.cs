using Sefirah.Platforms.Windows.Calling;
var created = new List<Fake>();
var lifecycle = new WatcherRecovery<Fake>(async () => { await Task.Yield(); var f = new Fake(); created.Add(f); return f; }, f => f.Subscribed++, f => f.Subscribed--, f => f.Started++, _ => Task.CompletedTask, _ => { }, 3);
await Task.WhenAll(lifecycle.StartAsync(), lifecycle.StartAsync());
Assert(created.Count == 1 && created[0].Subscribed == 1, "single initialization");
await Task.WhenAll(lifecycle.StoppedAsync(created[0]), lifecycle.StoppedAsync(created[0]));
Assert(created.Count == 2 && created[0].Subscribed == 0 && created[1].Subscribed == 1, "one reconnect and subscription");
await lifecycle.StoppedAsync(created[0]);
Assert(created.Count == 2 && !lifecycle.IsCurrent(created[0]), "stale stop");
await lifecycle.StoppedAsync(created[1]);
await lifecycle.StoppedAsync(created[2]);
await lifecycle.StoppedAsync(created[3]);
Assert(created.Count == 4 && created.All(f => f.Subscribed == 0), "bounded repeated stops");
var failed = new List<Fake>();
var errors = 0;
var broken = new WatcherRecovery<Fake>(() => { var f = new Fake(); failed.Add(f); return Task.FromResult(f); }, f => f.Subscribed++, f => f.Subscribed--, _ => throw new InvalidOperationException(), _ => Task.CompletedTask, _ => errors++, 3);
await broken.StartAsync();
Assert(failed.Count == 4 && errors == 4 && failed.All(f => f.Subscribed == 0), "bounded failed starts and detach");
var racing = new List<Fake>();
var guarded = new WatcherRecovery<Fake>(() => { var f = new Fake(); racing.Add(f); return Task.FromResult(f); }, _ => { }, _ => { }, _ => { }, _ => Task.CompletedTask, _ => { }, 1);
await guarded.StartAsync();
var snapshot = guarded.Snapshot;
var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var ready = false;
var cacheCount = 1;
var staleRefresh = PublishAfterAwait();
await guarded.StoppedAsync(snapshot!, () => { ready = false; cacheCount = 0; });
resume.SetResult();
await staleRefresh;
Assert(!ready, "stopped watcher rejects old async readiness result");
Assert(!guarded.RunIfCurrent(snapshot, () => cacheCount++) && cacheCount == 0, "stale event cannot repopulate cleared cache");
async Task PublishAfterAwait() { await resume.Task; guarded.RunIfCurrent(snapshot, () => ready = true); }
Console.WriteLine("7 watcher lifecycle checks passed");
static void Assert(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine($"PASS {message}"); }
sealed class Fake { public int Subscribed; public int Started; }
