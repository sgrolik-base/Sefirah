using System.Globalization;
using System.Text.Json.Nodes;
using Sefirah.Data.Models;

namespace Sefirah.Services.Integrations.Compass;

/// <summary>
/// Writes a user-confirmed call to Compass with the MCP tool <c>log_client_contact</c> (channel = call), through the durable
/// <see cref="CallOutbox"/>. Never sends anything without a <see cref="CompassCallConfirmation"/> in the store or while the setting is off.
/// <para>Idempotency: every request of one confirmation carries the same <c>idempotency_key</c>; Compass treats a repeat within 24 h as a
/// no-op that returns the original answer. Compass entries are append-only, so once <c>zapis_id</c> is known a newer version of the same
/// call (e.g. a re-imported duration) is not logged again. Compass has no lookup by key, so <see cref="ReconcileAsync"/> cannot search:
/// within <see cref="ReplayWindow"/> of the first attempt it reports NotFound, which makes the outbox send once more with the SAME key
/// (a safe replay, not a blind retry); later the entry stays Unknown until a person checks the client's history in Compass.</para>
/// <para>401 = sign in again, 429 = wait Retry-After, token endpoint unavailable = try later; all keep the entry Pending (Deferred). Timeout, transport failure or 5xx = Unknown.
/// A tool error (validation, client not found, no permission) = Rejected; it is never re-sent automatically. A JSON-RPC internal or
/// server-defined error may follow a committed write, so it is Unknown (same-key replay), not Rejected.</para>
/// </summary>
public sealed class CompassCallSink(CompassMcpClient mcp, CompassOAuthClient auth, ICompassSettings settings, CompassWriteStore store, TimeProvider? timeProvider = null) : ICallEventSink
{
    public const string ToolName = "log_client_contact";
    /// <summary>Compass keeps an idempotency key for 24 h; one hour of margin for clock skew and request time.</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromHours(23);
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(30);

    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private DateTimeOffset retryNotBefore = DateTimeOffset.MinValue;
    private bool needsReconnect;

    public CompassConnectionState State =>
        !settings.CompassWriteBackEnabled ? CompassConnectionState.Disabled
        : !auth.IsConnected ? CompassConnectionState.NotConnected
        : needsReconnect ? CompassConnectionState.NeedsReconnect
        : CompassConnectionState.Ready;

    /// <summary>Called after a successful sign-in.</summary>
    public void ResetConnectionState() => needsReconnect = false;

    /// <summary>A read (client search) found that sign-in is needed.</summary>
    public void MarkNeedsReconnect() => needsReconnect = true;

    public async Task<SinkOutcome> SendAsync(CallEvent callEvent, CancellationToken cancellationToken)
    {
        var record = store.Get(callEvent.DurableKey);
        if (record is null)
            return SinkOutcome.Rejected; // not confirmed by the user: never sent
        if (record.RemoteEntryId is not null)
            return SinkOutcome.Delivered;
        if (State != CompassConnectionState.Ready && State != CompassConnectionState.NeedsReconnect)
            return SinkOutcome.Deferred; // off or not signed in: nothing leaves the device
        if (time.GetUtcNow() < retryNotBefore)
            return SinkOutcome.Deferred;

        var previousAttempt = record.FirstSendAttemptUtc;
        // Persist the attempt before the request: after a crash or timeout the replay window is known.
        record = record with { FirstSendAttemptUtc = previousAttempt ?? time.GetUtcNow() };
        store.Update(record);

        CompassToolResult result;
        try
        {
            // A timeout or transport failure propagates: the outbox marks the entry Unknown and only reconciles it.
            result = await mcp.CallToolAsync(ToolName, BuildArguments(record), cancellationToken).ConfigureAwait(false);
        }
        catch (CompassReconnectRequiredException)
        {
            needsReconnect = true;
            store.Update(record with { FirstSendAttemptUtc = previousAttempt }); // nothing was sent
            return SinkOutcome.Deferred;
        }
        catch (CompassTokenUnavailableException)
        {
            // The token endpoint failed before the tool ran (or after Compass refused it with 401): nothing was sent, so the
            // replay window does not start and the write stays Pending instead of Unknown.
            store.Update(record with { FirstSendAttemptUtc = previousAttempt });
            return SinkOutcome.Deferred;
        }

        switch (result.Status)
        {
            case CompassCallStatus.Ok:
                needsReconnect = false;
                store.Update(record with { RemoteEntryId = ReadEntryId(result.Result) ?? "?" });
                return SinkOutcome.Delivered;
            case CompassCallStatus.Unauthorized:
                needsReconnect = true;
                store.Update(record with { FirstSendAttemptUtc = previousAttempt }); // refused before the tool ran
                return SinkOutcome.Deferred;
            case CompassCallStatus.RateLimited:
                retryNotBefore = time.GetUtcNow() + (result.RetryAfter is { } wait && wait > TimeSpan.Zero ? wait : DefaultRetryAfter);
                store.Update(record with { FirstSendAttemptUtc = previousAttempt });
                return SinkOutcome.Deferred;
            case CompassCallStatus.ToolError:
                store.Update(record with { RejectReason = Shorten(result.Message) });
                return SinkOutcome.Rejected;
            default:
                return SinkOutcome.Unknown; // 5xx: the write may have been committed
        }
    }

    public Task<SinkOutcome> ReconcileAsync(CallEvent callEvent, CancellationToken cancellationToken)
    {
        var record = store.Get(callEvent.DurableKey);
        SinkOutcome outcome;
        if (record is null)
            outcome = SinkOutcome.NotFound; // nothing is ever written without a confirmation
        else if (record.RemoteEntryId is not null)
            outcome = SinkOutcome.Delivered;
        else if (record.FirstSendAttemptUtc is not { } first)
            outcome = SinkOutcome.NotFound;
        else
            outcome = time.GetUtcNow() - first < ReplayWindow ? SinkOutcome.NotFound : SinkOutcome.Unknown;
        return Task.FromResult(outcome);
    }

    internal static JsonObject BuildArguments(CompassWriteRecord record)
    {
        var c = record.Confirmation;
        var args = new JsonObject
        {
            ["company_id"] = c.Client.CompanyId,
            ["text"] = c.Text,
            ["channel"] = "call",
            ["idempotency_key"] = CompassCallDraft.IdempotencyKey(record.DurableKey, record.Revision),
            ["occurred_at"] = c.Event.StartUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
        };
        if (c.NextStep is { } step)
            args["next_step"] = new JsonObject
            {
                ["text"] = step.Text,
                ["due"] = step.Due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["turn"] = step.Turn == CompassTurn.Client ? "client" : "me"
            };
        return args;
    }

    private static string? ReadEntryId(JsonNode? result) =>
        result is JsonObject o && o["zapis_id"] is JsonValue v
            ? (v.TryGetValue<string>(out var s) ? s : v.TryGetValue<long>(out var n) ? n.ToString(CultureInfo.InvariantCulture) : null)
            : null;

    private static string? Shorten(string? message) => message is null ? null : message.Length <= 300 ? message : message[..300];
}
