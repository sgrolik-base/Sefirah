using System.Net.Http;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sefirah.Data.Models;

namespace Sefirah.Services.Integrations.HubSpot;

/// <summary>
/// Writes a user-confirmed call outcome to HubSpot as a Call engagement (CRM Calls API v3) associated with the confirmed
/// contact/company/deal (F10). It never writes anything without a <see cref="CallWriteConfirmation"/> in the store.
/// <para>Idempotency: the remote engagement id is persisted per durable key; later versions are PATCHed. A create with an unknown
/// result is never re-POSTed: <see cref="ReconcileAsync"/> searches for our marker token in <c>hs_call_body</c>, and a miss is only
/// trusted after <see cref="SearchIndexGrace"/> (search indexing lag). 401 = reconnect needed, 429 = wait Retry-After, both keep the
/// entry Pending (<see cref="SinkOutcome.Deferred"/>); 5xx or a transport failure after a create = Unknown (reconcile).</para>
/// </summary>
public sealed class HubSpotCallSink(IHubSpotHttp http, IHubSpotCredentialStore credentials, CallWriteStore store, TimeProvider? timeProvider = null) : ICallEventSink
{
    public const string CallsPath = "/crm/v3/objects/calls";
    public static readonly TimeSpan SearchIndexGrace = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(10);

    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private string? rejectedToken;
    private DateTimeOffset retryNotBefore = DateTimeOffset.MinValue;

    public HubSpotConnectionState State
    {
        get
        {
            var credential = credentials.Get();
            if (credential is null)
                return HubSpotConnectionState.NotConfigured;
            return rejectedToken is not null && rejectedToken == credential.AccessToken
                ? HubSpotConnectionState.NeedsReconnect
                : HubSpotConnectionState.Ready;
        }
    }

    /// <summary>A read (contact lookup) got 401: the saved token is rejected until the user saves a new one.</summary>
    public void MarkCurrentTokenRejected()
    {
        if (credentials.Get() is { AccessToken: { Length: > 0 } token })
            rejectedToken = token;
    }

    /// <summary>Opaque per-call token (no phone number or device data) stored in the call body and used to find an uncertain create.</summary>
    public static string MarkerFor(string durableKey) =>
        "sefirah" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(durableKey)))[..20].ToLowerInvariant();

    public async Task<SinkOutcome> SendAsync(CallEvent callEvent, CancellationToken cancellationToken)
    {
        var record = store.Get(callEvent.DurableKey);
        if (record is null)
            return SinkOutcome.Rejected; // not confirmed by the user: never sent
        if (!TryGetUsableCredential(out var credential))
            return SinkOutcome.Deferred;
        if (record.Confirmation.Target.PortalId != credential.PortalId)
            return SinkOutcome.Rejected;
        if (time.GetUtcNow() < retryNotBefore)
            return SinkOutcome.Deferred;

        var properties = BuildProperties(record.Confirmation, callEvent);
        if (record.RemoteCallId is { } remoteId)
            return await UpdateAsync(remoteId, properties, credential, cancellationToken).ConfigureAwait(false);

        // Persist the attempt before the request: after a crash or timeout reconciliation knows a create may exist.
        record = record with { LastCreateAttemptUtc = time.GetUtcNow() };
        store.Update(record);
        var body = JsonSerializer.Serialize(new
        {
            properties,
            associations = new[]
            {
                new
                {
                    to = new { id = record.Confirmation.Target.ObjectId },
                    types = new[] { new { associationCategory = "HUBSPOT_DEFINED", associationTypeId = AssociationTypeId(record.Confirmation.Target.ObjectType) } }
                }
            }
        });
        // A timeout or transport failure propagates: the outbox marks the entry Unknown and only reconciles it.
        var response = await http.SendAsync(HttpMethod.Post, CallsPath, body, credential.AccessToken, cancellationToken).ConfigureAwait(false);
        if (IsSuccess(response.StatusCode))
        {
            if (TryReadId(response.Body) is not { } id)
                return SinkOutcome.Unknown;
            store.Update(record with { RemoteCallId = id });
            return SinkOutcome.Delivered;
        }
        return MapFailure(response, credential, createMayHaveCommitted: true);
    }

    public async Task<SinkOutcome> ReconcileAsync(CallEvent callEvent, CancellationToken cancellationToken)
    {
        var record = store.Get(callEvent.DurableKey);
        if (record is null)
            return SinkOutcome.NotFound; // nothing is ever created without a confirmation
        if (record.RemoteCallId is not null)
            return SinkOutcome.Delivered;
        if (record.LastCreateAttemptUtc is null)
            return SinkOutcome.NotFound;
        if (!TryGetUsableCredential(out var credential) || record.Confirmation.Target.PortalId != credential.PortalId
            || time.GetUtcNow() < retryNotBefore)
            return SinkOutcome.Unknown;

        var marker = MarkerFor(callEvent.DurableKey);
        var body = JsonSerializer.Serialize(new
        {
            filterGroups = new[] { new { filters = new[] { new { propertyName = "hs_call_body", @operator = "CONTAINS_TOKEN", value = marker } } } },
            properties = new[] { "hs_call_body" },
            limit = 10
        });
        var response = await http.SendAsync(HttpMethod.Post, CallsPath + "/search", body, credential.AccessToken, cancellationToken).ConfigureAwait(false);
        if (!IsSuccess(response.StatusCode))
        {
            MapFailure(response, credential, createMayHaveCommitted: true);
            return SinkOutcome.Unknown;
        }

        var ids = ReadMatchingIds(response.Body, marker);
        if (ids.Count > 0)
        {
            // Several matches can only come from earlier duplicates; keep the oldest id and leave the others for the user.
            store.Update(record with { RemoteCallId = ids.OrderBy(i => i.Length).ThenBy(i => i, StringComparer.Ordinal).First() });
            return SinkOutcome.Delivered;
        }
        return time.GetUtcNow() - record.LastCreateAttemptUtc.Value < SearchIndexGrace ? SinkOutcome.Unknown : SinkOutcome.NotFound;
    }

    private async Task<SinkOutcome> UpdateAsync(string remoteId, Dictionary<string, string> properties, HubSpotCredential credential, CancellationToken cancellationToken)
    {
        HubSpotHttpResponse response;
        try
        {
            response = await http.SendAsync(HttpMethod.Patch, $"{CallsPath}/{Uri.EscapeDataString(remoteId)}",
                JsonSerializer.Serialize(new { properties }), credential.AccessToken, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return SinkOutcome.Deferred; // an update of a known id is idempotent, so it can simply be sent again later
        }
        return IsSuccess(response.StatusCode) ? SinkOutcome.Delivered : MapFailure(response, credential, createMayHaveCommitted: false);
    }

    private SinkOutcome MapFailure(HubSpotHttpResponse response, HubSpotCredential credential, bool createMayHaveCommitted)
    {
        switch (response.StatusCode)
        {
            case 401:
                rejectedToken = credential.AccessToken;
                return SinkOutcome.Deferred;
            case 429:
                retryNotBefore = time.GetUtcNow() + (response.RetryAfter ?? DefaultRetryAfter);
                return SinkOutcome.Deferred;
            case >= 500:
                return createMayHaveCommitted ? SinkOutcome.Unknown : SinkOutcome.Deferred;
            default:
                return SinkOutcome.Rejected; // 400 validation, 403 missing scope, 404 deleted record: needs a person
        }
    }

    private bool TryGetUsableCredential(out HubSpotCredential credential)
    {
        credential = credentials.Get()!;
        if (credential is null || string.IsNullOrWhiteSpace(credential.AccessToken) || string.IsNullOrWhiteSpace(credential.PortalId))
            return false;
        if (rejectedToken is not null && rejectedToken != credential.AccessToken)
            rejectedToken = null; // the user reconnected with a new token
        return rejectedToken is null;
    }

    internal static Dictionary<string, string> BuildProperties(CallWriteConfirmation confirmation, CallEvent callEvent)
    {
        var outgoing = callEvent.Direction == CallDirection.Outgoing;
        var outcome = CallBusinessOutcomeText.ToCzech(confirmation.Outcome);
        var lines = new List<string>
        {
            "Výsledek: " + outcome,
            "Technický stav: " + callEvent.TechnicalState
        };
        if (!string.IsNullOrWhiteSpace(confirmation.Note))
            lines.Add("Poznámka: " + confirmation.Note.Replace("\r\n", "\n"));
        lines.Add("Sefirah ID: " + MarkerFor(callEvent.DurableKey));

        var properties = new Dictionary<string, string>
        {
            ["hs_timestamp"] = callEvent.StartUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["hs_call_title"] = "Hovor (Sefirah) – " + outcome,
            ["hs_call_body"] = string.Join("<br>", lines.Select(EscapeHtml)).Replace("\n", "<br>"),
            ["hs_call_direction"] = outgoing ? "OUTBOUND" : "INBOUND",
            ["hs_call_duration"] = (callEvent.DurationSeconds * 1000).ToString(CultureInfo.InvariantCulture)
        };
        properties[outgoing ? "hs_call_to_number" : "hs_call_from_number"] = callEvent.Number;
        return properties;
    }

    /// <summary>HubSpot-defined association types for call -> contact/company/deal (Calls API guide).</summary>
    internal static int AssociationTypeId(CrmObjectType type) => type switch
    {
        CrmObjectType.Contact => 194,
        CrmObjectType.Company => 182,
        CrmObjectType.Deal => 206,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static string EscapeHtml(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static bool IsSuccess(int statusCode) => statusCode is >= 200 and < 300;

    private static string? TryReadId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> ReadMatchingIds(string body, string marker)
    {
        var ids = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return ids;
            foreach (var result in results.EnumerateArray())
            {
                // Double-check the token: CONTAINS_TOKEN matching is HubSpot's, the marker must really be in the body.
                if (result.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && result.TryGetProperty("properties", out var props) && props.TryGetProperty("hs_call_body", out var callBody)
                    && callBody.ValueKind == JsonValueKind.String && callBody.GetString()!.Contains(marker, StringComparison.Ordinal))
                    ids.Add(id.GetString()!);
            }
        }
        catch (JsonException)
        {
        }
        return ids;
    }
}
