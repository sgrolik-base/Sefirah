using System.Text.Json.Serialization;
using Sefirah.Utils;

namespace Sefirah.Data.Models;

public enum CallDirection { Incoming, Outgoing }

/// <summary>
/// One phone-call fact for integrations (F09). Durable identity is <see cref="DeviceId"/> + <see cref="CallLogId"/>;
/// <see cref="EventVersion"/> increases when the same call is re-imported with different content (e.g. updated duration).
/// Carries only the technical state reported by the phone (Android call-log type). The business outcome of a call
/// is entered by a human in the CRM step and is never derived from duration here.
/// </summary>
public sealed record CallEvent(
    string DeviceId,
    long CallLogId,
    int EventVersion,
    string Number,
    CallDirection Direction,
    DateTimeOffset StartUtc,
    long DurationSeconds,
    string TechnicalState,
    string? CrmContextRef)
{
    [JsonIgnore]
    public string DurableKey => GetKey(DeviceId, CallLogId);

    /// <summary>Same key format as <c>CallLogEntity.GetKey</c>, so the outbox and the app database agree on identity.</summary>
    public static string GetKey(string deviceId, long callLogId) => $"{deviceId}:{callLogId}";

    /// <param name="technicalState">The phone's call-log type name (<c>CallLogType.ToString()</c>), e.g. Outgoing, Missed.</param>
    /// <param name="crmContextRef">Optional opaque reference to a CRM context (never a name or phone number).</param>
    public static CallEvent Create(
        string deviceId,
        long callLogId,
        string phoneNumber,
        bool isOutgoing,
        string technicalState,
        long timestampMillis,
        long durationSeconds,
        string? crmContextRef = null) => new(
            deviceId,
            callLogId,
            1,
            PhoneNumberUtils.CleanDialInput(phoneNumber),
            isOutgoing ? CallDirection.Outgoing : CallDirection.Incoming,
            DateTimeOffset.FromUnixTimeMilliseconds(timestampMillis),
            durationSeconds,
            technicalState,
            crmContextRef);

    /// <summary>True when everything except <see cref="EventVersion"/> matches.</summary>
    public bool HasSameContent(CallEvent other) => this with { EventVersion = 0 } == other with { EventVersion = 0 };
}
