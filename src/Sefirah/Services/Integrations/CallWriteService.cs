using Sefirah.Utils;

namespace Sefirah.Services.Integrations;

/// <summary>The call started before the cutoff of an earlier retention purge, so it is not queued (it may have been written and purged).</summary>
public sealed class CallWriteExpiredException()
    : InvalidOperationException("Hovor je starší než nastavená retence historie, do HubSpotu se nezapíše.");

/// <summary>
/// The only path from a post-call draft to a CRM write (F10): the user's confirmation is stored first, then the call is queued in
/// the durable <see cref="CallOutbox"/> and processed once. A call that already has a confirmation keeps it (no silent rewrite of
/// what the user approved); the outbox then only finishes or reconciles the earlier write. The one exception is a write HubSpot
/// definitively rejected (Failed, no remote id): the user may correct the draft and confirm it again, which sends it once more.
/// </summary>
public sealed class CallWriteService(CallOutbox outbox, CallWriteStore store, ICallEventSink sink, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public CallWriteRecord? Get(string durableKey) => store.Get(durableKey);

    /// <summary>True when the stored write was rejected by HubSpot and never created, so a corrected draft may replace it.</summary>
    public bool CanReconfirm(string durableKey) =>
        GetOutboxEntry(durableKey)?.State == OutboxState.Failed && store.Get(durableKey)?.RemoteCallId is null;

    /// <summary>
    /// Returns the outbox state of the call after one processing pass (Done when it was written earlier and purged from the outbox).
    /// Throws <see cref="InvalidOperationException"/> while the draft is incomplete and <see cref="CallWriteExpiredException"/> for
    /// a call older than an earlier retention purge; in both cases nothing is stored or sent.
    /// </summary>
    public async Task<OutboxState?> ConfirmAndSendAsync(CallWriteDraft draft, CancellationToken cancellationToken)
    {
        var key = draft.Event.DurableKey;
        var existing = store.Get(key);
        var reconfirm = existing is not null && CanReconfirm(key);
        if (existing is null || reconfirm)
            store.SaveConfirmation(draft.Confirm(time.GetUtcNow())); // throws while the draft is incomplete: nothing is queued

        if (await outbox.EnqueueAsync(draft.Event).ConfigureAwait(false) == EnqueueResult.Expired)
        {
            if (store.Get(key)?.RemoteCallId is not null)
                return OutboxState.Done; // written earlier, then purged by retention
            store.RemoveUnsent(key);
            throw new CallWriteExpiredException();
        }
        if (existing is null || reconfirm)
            await outbox.RequeueFailedAsync(key).ConfigureAwait(false); // a fresh confirmation for a definitively rejected entry
        await outbox.ProcessAsync(sink, cancellationToken).ConfigureAwait(false);
        // An entry that started Unknown (e.g. after a corrupted outbox file) is only reconciled in the first pass. NotFound means
        // the sink definitely has no record, so the user's one confirm may finish the send now instead of needing a second click.
        if (GetOutboxEntry(key) is { State: OutboxState.Pending, LastError: nameof(SinkOutcome.NotFound) })
            await outbox.ProcessAsync(sink, cancellationToken).ConfigureAwait(false);
        return GetEffectiveState(key);
    }

    /// <summary>Outbox state and last error of a call, for the UI.</summary>
    public OutboxEntry? GetOutboxEntry(string durableKey) => outbox.Snapshot().FirstOrDefault(e => e.Event.DurableKey == durableKey);

    /// <summary>Outbox state, or Done for a written call no longer in the outbox; null when it is not queued.</summary>
    public OutboxState? GetEffectiveState(string durableKey) =>
        GetOutboxEntry(durableKey)?.State ?? (store.Get(durableKey)?.RemoteCallId is not null ? OutboxState.Done : null);

    /// <summary>
    /// Retention (F15) for <c>call-writes.json</c>: run after <see cref="CallOutbox.PurgeDoneAsync"/>. Confirmations of calls that
    /// are no longer queued and started before now - <paramref name="retentionDays"/> lose number, name and note (written calls keep
    /// only the remote id as a duplicate guard; unsent ones are removed). 0 or an unsupported value keeps everything.
    /// </summary>
    public int PurgeConfirmations(int retentionDays)
    {
        retentionDays = ExportRetention.Normalize(retentionDays);
        if (retentionDays <= 0)
            return 0;
        var queued = outbox.Snapshot().Select(e => e.Event.DurableKey).ToHashSet(StringComparer.Ordinal);
        return store.PurgeBefore(time.GetUtcNow().AddDays(-retentionDays), queued);
    }
}
