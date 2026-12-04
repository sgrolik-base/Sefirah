using System.Text.Json.Nodes;
using Sefirah.Utils;

namespace Sefirah.Services.Integrations.Compass;

public enum CompassSearchStatus { Ok, Disabled, ReconnectRequired, RateLimited, Failed }

/// <param name="Message">Compass's refusal text for the UI, if any.</param>
public sealed record CompassSearchResult(CompassSearchStatus Status, IReadOnlyList<CompassClient> Clients, string? Message = null);

/// <summary>
/// The only path from a Compass post-call draft to a write: the user's confirmation is stored first, then the call is queued in its
/// own durable <see cref="CallOutbox"/> (separate file from HubSpot's) and processed once. Off by default: with the setting off nothing
/// is searched, stored or sent. A stored confirmation is kept as approved; only a write Compass definitively rejected may be corrected
/// and confirmed again, which starts a new revision (new idempotency key).
/// </summary>
public sealed class CompassCallService(CallOutbox outbox, CompassWriteStore store, CompassCallSink sink, CompassMcpClient mcp, ICompassSettings settings, TimeProvider? timeProvider = null)
{
    public const string SearchToolName = "search_clients";
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    public CompassWriteRecord? Get(string durableKey) => store.Get(durableKey);

    public bool CanReconfirm(string durableKey) =>
        GetOutboxEntry(durableKey)?.State == OutboxState.Failed && store.Get(durableKey)?.RemoteEntryId is null;

    /// <summary>
    /// Read-only client search by the text the user typed (name, domain, IČO …). Never picks a result; the draft requires a choice.
    /// </summary>
    public async Task<CompassSearchResult> SearchClientsAsync(string query, CancellationToken cancellationToken)
    {
        if (!settings.CompassWriteBackEnabled)
            return new CompassSearchResult(CompassSearchStatus.Disabled, []);
        query = query.Trim();
        if (query.Length is < 2 or > 100)
            return new CompassSearchResult(CompassSearchStatus.Failed, [], "Zadejte 2 až 100 znaků.");
        CompassToolResult result;
        try
        {
            result = await mcp.CallToolAsync(SearchToolName, new JsonObject { ["dotaz"] = query, ["limit"] = 10 }, cancellationToken).ConfigureAwait(false);
        }
        catch (CompassReconnectRequiredException)
        {
            sink.MarkNeedsReconnect();
            return new CompassSearchResult(CompassSearchStatus.ReconnectRequired, []);
        }
        catch (CompassTokenUnavailableException)
        {
            return new CompassSearchResult(CompassSearchStatus.Failed, [], "přihlášení do Compassu je dočasně nedostupné, zkuste to za chvíli");
        }
        return result.Status switch
        {
            CompassCallStatus.Ok => new CompassSearchResult(CompassSearchStatus.Ok, ParseClients(result.Result)),
            CompassCallStatus.Unauthorized => Reconnect(),
            CompassCallStatus.RateLimited => new CompassSearchResult(CompassSearchStatus.RateLimited, []),
            _ => new CompassSearchResult(CompassSearchStatus.Failed, [], result.Message)
        };

        CompassSearchResult Reconnect()
        {
            sink.MarkNeedsReconnect();
            return new CompassSearchResult(CompassSearchStatus.ReconnectRequired, []);
        }
    }

    /// <summary>
    /// Stores the confirmation, queues and processes the call once; returns its outbox state. Throws <see cref="InvalidOperationException"/>
    /// when the feature is off or the draft is incomplete, and <see cref="CallWriteExpiredException"/> for a call older than an earlier
    /// retention purge; in those cases nothing is stored or sent.
    /// </summary>
    public async Task<OutboxState?> ConfirmAndSendAsync(CompassCallDraft draft, CancellationToken cancellationToken)
    {
        if (!settings.CompassWriteBackEnabled)
            throw new InvalidOperationException("Zápis do Compassu je vypnutý (Nastavení → Obecné).");
        var key = draft.Event.DurableKey;
        var existing = store.Get(key);
        var reconfirm = existing is not null && CanReconfirm(key);
        if (existing is null || reconfirm)
            store.SaveConfirmation(draft.Confirm(time.GetUtcNow(), DateOnly.FromDateTime(time.GetLocalNow().DateTime)));

        if (await outbox.EnqueueAsync(draft.Event).ConfigureAwait(false) == EnqueueResult.Expired)
        {
            if (store.Get(key)?.RemoteEntryId is not null)
                return OutboxState.Done;
            store.RemoveUnsent(key);
            throw new CallWriteExpiredException();
        }
        if (existing is null || reconfirm)
            await outbox.RequeueFailedAsync(key).ConfigureAwait(false);
        await outbox.ProcessAsync(sink, cancellationToken).ConfigureAwait(false);
        // Reconcile said "safe to replay" (NotFound): the one confirm may finish now; the replay reuses the same idempotency key.
        if (GetOutboxEntry(key) is { State: OutboxState.Pending, LastError: nameof(SinkOutcome.NotFound) })
            await outbox.ProcessAsync(sink, cancellationToken).ConfigureAwait(false);
        return GetEffectiveState(key);
    }

    public OutboxEntry? GetOutboxEntry(string durableKey) => outbox.Snapshot().FirstOrDefault(e => e.Event.DurableKey == durableKey);

    public OutboxState? GetEffectiveState(string durableKey) =>
        GetOutboxEntry(durableKey)?.State ?? (store.Get(durableKey)?.RemoteEntryId is not null ? OutboxState.Done : null);

    /// <summary>
    /// Retention (F15): purges finished entries of the Compass outbox, then the confirmations of calls no longer queued (written ones
    /// stay as tombstones without number, name or text). 0 or an unsupported value keeps everything.
    /// </summary>
    public async Task<int> PurgeAsync(int retentionDays)
    {
        retentionDays = ExportRetention.Normalize(retentionDays);
        if (retentionDays <= 0)
            return 0;
        await outbox.PurgeDoneAsync(retentionDays).ConfigureAwait(false);
        var queued = outbox.Snapshot().Select(e => e.Event.DurableKey).ToHashSet(StringComparer.Ordinal);
        return store.PurgeBefore(time.GetUtcNow().AddDays(-retentionDays), queued);
    }

    /// <summary>
    /// Reads clients from a <c>search_clients</c> result. The exact result shape is not documented (UNVERIFIED), so this accepts an
    /// array at the root or in the first array-valued property, and per item a company id (<c>company_id</c>, <c>companyId</c>,
    /// <c>hubspot_company_id</c>, <c>id</c>) and a name (<c>nazev</c>, <c>name</c>, <c>jmeno</c>). Items without a valid id are skipped.
    /// </summary>
    internal static IReadOnlyList<CompassClient> ParseClients(JsonNode? result)
    {
        var items = result as JsonArray
            ?? (result as JsonObject)?.Select(p => p.Value).OfType<JsonArray>().FirstOrDefault();
        if (items is null)
            return [];
        var clients = new List<CompassClient>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = First(item, "company_id", "companyId", "hubspot_company_id", "id");
            if (id is null || id.Length > 40 || !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                continue;
            var name = First(item, "nazev", "name", "jmeno") ?? id;
            var detail = First(item, "domena", "domain");
            var client = new CompassClient(id, name, detail);
            if (!clients.Any(c => c.CompanyId == id))
                clients.Add(client);
        }
        return clients;
    }

    private static string? First(JsonObject item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item[name] is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    return s.Trim();
                if (v.TryGetValue<long>(out var n))
                    return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return null;
    }
}
