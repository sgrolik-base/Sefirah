using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sefirah.Data.Enums;
using Sefirah.Utils;

namespace Sefirah.Services;

/// <summary>
/// One call event for the Call Cockpit (contract v1: dial | ringing | active | ended).
/// </summary>
public sealed record CockpitCallEvent(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("direction")] string Direction,
    [property: JsonPropertyName("number")] string Number,
    [property: JsonPropertyName("contact_name")] string? ContactName,
    [property: JsonPropertyName("ts")] string Ts);

/// <summary>
/// Pure helpers for building call events (no I/O, unit-tested in tests/Sefirah.LogicChecks).
/// </summary>
public static class CallEventPayload
{
    public const string Dial = "dial";
    public const string Ringing = "ringing";
    public const string Active = "active";
    public const string Ended = "ended";

    public const string Incoming = "incoming";
    public const string Outgoing = "outgoing";

    public const string DefaultUrl = "http://127.0.0.1:8787/api/call-event";

    private const int MaxNameLength = 200;

    public static string? TypeForStatus(CallingPhoneCallStatus status) => status switch
    {
        CallingPhoneCallStatus.Dialing => Dial,
        CallingPhoneCallStatus.Incoming => Ringing,
        CallingPhoneCallStatus.Talking => Active,
        CallingPhoneCallStatus.Ended or CallingPhoneCallStatus.Lost => Ended,
        _ => null,
    };

    /// <summary>Digits with a leading '+', E.164 when the number can be parsed.</summary>
    public static string CleanNumber(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : PhoneNumberUtils.CleanDialInput(PhoneNumberUtils.Normalize(raw));

    /// <summary>Contact name, or null when there is none or it is only a number.</summary>
    public static string? ContactNameOrNull(string? displayName)
    {
        var name = displayName?.Trim();
        if (string.IsNullOrEmpty(name) || PhoneNumberUtils.IsPhoneNumber(name))
            return null;
        return name.Length > MaxNameLength ? name[..MaxNameLength] : name;
    }

    /// <summary>Only http://127.0.0.1 or http://localhost targets are allowed.</summary>
    public static bool IsAllowedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttp
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host == "127.0.0.1" || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    public static string FormatTimestamp(DateTimeOffset time) =>
        time.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static string ToJson(CockpitCallEvent callEvent) => JsonSerializer.Serialize(callEvent);
}

/// <summary>
/// Remembers what was already sent per call so each event type goes out at most once per call_id.
/// Thread-safe; keeps only the most recent calls.
/// </summary>
public sealed class CallEventTracker
{
    private const int MaxCalls = 256;

    /// <summary>Events for the same key closer together than this belong to the same call.</summary>
    public static readonly TimeSpan KeyWindow = TimeSpan.FromSeconds(60);

    private sealed class CallState
    {
        public readonly HashSet<string> Sent = [];
        public string? Direction;
        public string Number = string.Empty;
        public string? ContactName;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, CallState> calls = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    private readonly Dictionary<string, (string Id, DateTimeOffset LastSeen)> openCallIdByKey = new(StringComparer.Ordinal);

    public int OpenKeyCount
    {
        get { lock (gate) return openCallIdByKey.Count; }
    }

    public bool WasSent(string callId, string type)
    {
        lock (gate)
            return calls.TryGetValue(callId, out var state) && state.Sent.Contains(type);
    }

    /// <summary>
    /// Returns the event to send, or null when this type was already sent for the call.
    /// Direction comes from the caller (null = unknown), else ringing means incoming and dial outgoing;
    /// the first known direction sticks, and "outgoing" is used only while none is known.
    /// Number and contact name seen earlier fill in later events that lack them.
    /// </summary>
    public CockpitCallEvent? Observe(string callId, string type, string? rawNumber, string? displayName, DateTimeOffset now, string? direction = null)
    {
        lock (gate)
        {
            if (!calls.TryGetValue(callId, out var state))
            {
                state = new CallState();
                calls[callId] = state;
                order.Enqueue(callId);
                while (order.Count > MaxCalls)
                    calls.Remove(order.Dequeue());
            }

            if (!state.Sent.Add(type))
                return null;

            var number = CallEventPayload.CleanNumber(rawNumber);
            if (number.Length > 0)
                state.Number = number;
            state.ContactName = CallEventPayload.ContactNameOrNull(displayName) ?? state.ContactName;
            state.Direction ??= direction ?? type switch
            {
                CallEventPayload.Ringing => CallEventPayload.Incoming,
                CallEventPayload.Dial => CallEventPayload.Outgoing,
                _ => null,
            };

            return new CockpitCallEvent(1, "sefirah", callId, type, state.Direction ?? CallEventPayload.Outgoing, state.Number, state.ContactName,
                CallEventPayload.FormatTimestamp(now));
        }
    }

    /// <summary>
    /// Call id for sources without one (e.g. phone app call notifications keyed by device + number).
    /// Reuses the open call for the key while its events are at most <see cref="KeyWindow"/> apart;
    /// "ended" closes the call, so only "ended" or a longer gap starts a new call_id.
    /// Keys idle longer than the window are dropped and at most MaxCalls keys are kept.
    /// </summary>
    public string CallIdForKey(string key, string type, DateTimeOffset now)
    {
        lock (gate)
        {
            foreach (var stale in openCallIdByKey.Where(p => now - p.Value.LastSeen > KeyWindow).Select(p => p.Key).ToList())
                openCallIdByKey.Remove(stale);

            var id = openCallIdByKey.TryGetValue(key, out var open) ? open.Id : "sefirah-" + Guid.NewGuid().ToString("N");
            if (type == CallEventPayload.Ended)
            {
                openCallIdByKey.Remove(key);
                return id;
            }

            openCallIdByKey[key] = (id, now);
            while (openCallIdByKey.Count > MaxCalls)
                openCallIdByKey.Remove(Enumerable.MinBy(openCallIdByKey, p => p.Value.LastSeen).Key);
            return id;
        }
    }
}
