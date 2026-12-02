using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sefirah.Data.Models;
using Sefirah.Utils;

namespace Sefirah.Services.Integrations;

public enum OutboxState { Pending, InFlight, Done, Failed, Unknown }

/// <summary>
/// Result reported by a sink. <see cref="Unknown"/> means the remote side may or may not have committed
/// (timeout, crash, 5xx after write); <see cref="NotFound"/> is only meaningful from reconciliation and
/// means the remote side definitely has no record, so a new send is safe. <see cref="Deferred"/> means the remote side
/// definitely did not commit and asked to try later (rate limit, reconnect needed, not configured): a send stays Pending.
/// </summary>
public enum SinkOutcome { Delivered, Rejected, Unknown, NotFound, Deferred }

/// <summary><see cref="Expired"/>: a new key for a call that started before the cutoff of an earlier purge. It may have been delivered and purged, so it is not queued again.</summary>
public enum EnqueueResult { Added, Unchanged, VersionBumped, Expired }

/// <summary>Destination for call events (e.g. a CRM adapter). Implementations must be idempotent on <see cref="CallEvent.DurableKey"/>.</summary>
public interface ICallEventSink
{
    Task<SinkOutcome> SendAsync(CallEvent callEvent, CancellationToken cancellationToken);

    /// <summary>Looks up whether an earlier, uncertain send was committed. Must never create a record.</summary>
    Task<SinkOutcome> ReconcileAsync(CallEvent callEvent, CancellationToken cancellationToken);
}

/// <param name="SentVersion">Highest <see cref="CallEvent.EventVersion"/> handed to the sink (set when the entry goes InFlight); 0 = never sent by this outbox.</param>
public sealed record OutboxEntry(CallEvent Event, OutboxState State, DateTimeOffset UpdatedUtc, int Attempts, string? LastError, int SentVersion = 0);

/// <summary>
/// Durable JSON-file outbox for call events (F09). One entry per <see cref="CallEvent.DurableKey"/>; every state change is
/// written atomically (temp file + replace) before the next step. An entry found InFlight after a restart becomes
/// Unknown and is only ever reconciled, never blindly re-sent. A corrupted file is kept as a <c>.bad</c> copy and from then on
/// every new entry starts Unknown, so it is reconciled before any send. A file that cannot be read (locked, no access) is
/// never overwritten: <see cref="LoadError"/> is set and every operation retries the load first.
/// </summary>
public sealed class CallOutbox
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string filePath;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, OutboxEntry> entries = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<OutboxEntry> published = [];

    public CallOutbox(string filePath, TimeProvider? timeProvider = null)
    {
        this.filePath = filePath;
        time = timeProvider ?? TimeProvider.System;
        try
        {
            Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoadError = ex.GetType().Name;
        }
    }

    /// <summary>Exception type name when the outbox file could not be read at startup (e.g. locked); null once loaded.</summary>
    public string? LoadError { get; private set; }

    private DateTimeOffset? purgedBeforeUtc;
    private bool reconcileNewEntries;

    /// <summary>Path of the preserved copy when the outbox file could not be read at startup; otherwise null.</summary>
    public string? CorruptBackupPath { get; private set; }

    public IReadOnlyList<OutboxEntry> Snapshot() => published;

    public async Task<EnqueueResult> EnqueueAsync(CallEvent callEvent)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            var now = time.GetUtcNow();
            if (!entries.TryGetValue(callEvent.DurableKey, out var existing))
            {
                if (purgedBeforeUtc is { } purgedBefore && callEvent.StartUtc < purgedBefore)
                    return EnqueueResult.Expired;

                entries[callEvent.DurableKey] = reconcileNewEntries
                    ? new OutboxEntry(callEvent with { EventVersion = 1 }, OutboxState.Unknown, now, 0, "RecoveredAfterCorruption")
                    : new OutboxEntry(callEvent with { EventVersion = 1 }, OutboxState.Pending, now, 0, null);
                Save();
                return EnqueueResult.Added;
            }

            if (existing.Event.HasSameContent(callEvent))
                return EnqueueResult.Unchanged;

            // Finished entries must deliver the new version; InFlight/Unknown keep their state so reconciliation runs first.
            var state = existing.State is OutboxState.Done or OutboxState.Failed ? OutboxState.Pending : existing.State;
            entries[callEvent.DurableKey] = existing with
            {
                Event = callEvent with { EventVersion = existing.Event.EventVersion + 1 },
                State = state,
                UpdatedUtc = now
            };
            Save();
            return EnqueueResult.VersionBumped;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Sets a Failed entry back to Pending after the user explicitly confirmed a corrected draft. Failed means the sink
    /// definitely did not commit, so one new send is safe. Returns false when the entry is missing or not Failed.
    /// </summary>
    public async Task<bool> RequeueFailedAsync(string durableKey)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            if (!entries.TryGetValue(durableKey, out var entry) || entry.State != OutboxState.Failed)
                return false;
            entries[durableKey] = entry with { State = OutboxState.Pending, UpdatedUtc = time.GetUtcNow(), LastError = "Reconfirmed" };
            Save();
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// One pass: Unknown entries are reconciled, Pending entries are sent once. Failed entries are not retried
    /// automatically. A send that throws or times out becomes Unknown (it may have been committed remotely).
    /// </summary>
    public async Task ProcessAsync(ICallEventSink sink, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            foreach (var key in entries.Keys.ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = entries[key];
                if (entry.State == OutboxState.Unknown)
                {
                    var (outcome, error) = await Call(() => sink.ReconcileAsync(entry.Event, cancellationToken)).ConfigureAwait(false);
                    // Reconciliation is by durable key, so Delivered only proves the version that was sent. A newer local
                    // version goes back to Pending and is sent once as an idempotent update. SentVersion 0 (recovered after a
                    // corrupted file, never sent by this outbox): the remote record exists, so it is Done; later changes still bump.
                    var stale = outcome == SinkOutcome.Delivered && entry.SentVersion > 0 && entry.SentVersion < entry.Event.EventVersion;
                    var state = outcome switch
                    {
                        SinkOutcome.Delivered => stale ? OutboxState.Pending : OutboxState.Done,
                        SinkOutcome.NotFound => OutboxState.Pending,
                        SinkOutcome.Rejected => OutboxState.Failed,
                        _ => OutboxState.Unknown
                    };
                    entries[key] = entry with { State = state, UpdatedUtc = time.GetUtcNow(), LastError = stale ? "NewerVersionPending" : error };
                    Save();
                }
                else if (entry.State == OutboxState.Pending)
                {
                    var inFlight = entry with { State = OutboxState.InFlight, Attempts = entry.Attempts + 1, UpdatedUtc = time.GetUtcNow(), SentVersion = entry.Event.EventVersion };
                    entries[key] = inFlight;
                    Save();

                    var (outcome, error) = await Call(() => sink.SendAsync(entry.Event, cancellationToken)).ConfigureAwait(false);
                    var state = outcome switch
                    {
                        SinkOutcome.Delivered => OutboxState.Done,
                        SinkOutcome.Rejected => OutboxState.Failed,
                        SinkOutcome.Deferred => OutboxState.Pending,
                        _ => OutboxState.Unknown
                    };
                    // Deferred = definitely not committed, so this version was not handed over after all.
                    var sentVersion = outcome == SinkOutcome.Deferred ? entry.SentVersion : inFlight.SentVersion;
                    entries[key] = inFlight with { State = state, UpdatedUtc = time.GetUtcNow(), LastError = error, SentVersion = sentVersion };
                    Save();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Removes Done and Failed entries whose call started and which were last updated before now - <paramref name="retentionDays"/>,
    /// and <c>.bad</c> copies older than that. Failed is final (definitively rejected, never retried automatically), so it follows
    /// the retention like Done. Pending, InFlight and Unknown entries are kept on purpose until they are sent or reconciled:
    /// dropping an uncertain write could lose it or, after a re-import, duplicate it. The cutoff is remembered, so a purged call that is imported again returns
    /// <see cref="EnqueueResult.Expired"/> instead of being sent again. 0 or an unsupported value (see
    /// <see cref="ExportRetention.Normalize"/>) keeps everything.
    /// </summary>
    public async Task<int> PurgeDoneAsync(int retentionDays)
    {
        retentionDays = ExportRetention.Normalize(retentionDays);
        if (retentionDays <= 0)
            return 0;

        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnsureLoaded();
            var cutoff = time.GetUtcNow().AddDays(-retentionDays);
            if (purgedBeforeUtc is null || cutoff > purgedBeforeUtc)
                purgedBeforeUtc = cutoff;
            var expired = entries
                .Where(e => e.Value.State is OutboxState.Done or OutboxState.Failed && e.Value.UpdatedUtc < cutoff && e.Value.Event.StartUtc < cutoff)
                .Select(e => e.Key)
                .ToList();
            foreach (var key in expired)
                entries.Remove(key);
            if (expired.Count > 0)
                Save();
            PurgeBadCopies(cutoff);
            return expired.Count;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<(SinkOutcome Outcome, string? Error)> Call(Func<Task<SinkOutcome>> action)
    {
        try
        {
            var outcome = await action().ConfigureAwait(false);
            return (outcome, outcome == SinkOutcome.Delivered ? null : outcome.ToString());
        }
        catch (Exception ex)
        {
            // Type name only: messages from remote APIs may echo personal data.
            return (SinkOutcome.Unknown, ex.GetType().Name);
        }
    }

    private void EnsureLoaded()
    {
        if (LoadError is null)
            return;
        Load(); // throws again while the file is still unreadable; nothing is written in that case
        LoadError = null;
    }

    private void PurgeBadCopies(DateTimeOffset cutoff)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        if (!Directory.Exists(folder))
            return;

        var prefix = Path.GetFileName(filePath) + ".";
        Exception? firstError = null;
        foreach (var bad in Directory.EnumerateFiles(folder, prefix + "*.bad"))
        {
            var stamp = Path.GetFileName(bad)[prefix.Length..^".bad".Length];
            if (!DateTimeOffset.TryParseExact(stamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created) || created >= cutoff)
                continue;
            try
            {
                File.Delete(bad);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                firstError ??= ex;
            }
        }
        if (firstError is not null)
            ExceptionDispatchInfo.Throw(firstError);
    }

    private void Load()
    {
        entries.Clear();
        if (!File.Exists(filePath))
            return;

        OutboxFile? file;
        try
        {
            file = JsonSerializer.Deserialize<OutboxFile>(File.ReadAllText(filePath), JsonOptions);
            if (file?.Entries is null || file.Entries.Any(e => e?.Event?.DeviceId is null))
                throw new JsonException("Outbox file has no valid entries.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = $"{filePath}.{time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.bad";
            File.Copy(filePath, backup, overwrite: true); // if this throws, the corrupt file stays untouched and the load is retried later
            CorruptBackupPath = backup;
            reconcileNewEntries = true;
            return;
        }

        var loaded = file.Entries;
        purgedBeforeUtc = file.PurgedBeforeUtc;
        reconcileNewEntries = file.ReconcileNewEntries;
        var recovered = false;
        foreach (var entry in loaded)
        {
            if (entry.State == OutboxState.InFlight)
            {
                entries[entry.Event.DurableKey] = entry with { State = OutboxState.Unknown, LastError = "InterruptedInFlight" };
                recovered = true;
            }
            else
            {
                entries[entry.Event.DurableKey] = entry;
            }
        }

        if (recovered)
            Save();
        else
            published = entries.Values.ToList();
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var temp = filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new OutboxFile(1, entries.Values.ToList(), purgedBeforeUtc, reconcileNewEntries), JsonOptions));
        File.Move(temp, filePath, overwrite: true);
        published = entries.Values.ToList();
    }

    private sealed record OutboxFile(int Version, List<OutboxEntry> Entries, DateTimeOffset? PurgedBeforeUtc = null, bool ReconcileNewEntries = false);
}
