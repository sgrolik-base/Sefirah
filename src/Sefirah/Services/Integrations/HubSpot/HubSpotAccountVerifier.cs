using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace Sefirah.Services.Integrations.HubSpot;

public sealed record HubSpotSaveResult(bool Saved, string Message);

/// <summary>
/// Saving HubSpot credentials: the portal id is read from HubSpot for the token (read-only <c>GET /account-info/v3/details</c>),
/// never taken from user input, so the "target portal must match the token's portal" guard in <see cref="HubSpotCallSink"/>
/// compares against a verified value. A typed portal id is optional and must match. Nothing is saved when verification fails.
/// </summary>
public static class HubSpotAccountVerifier
{
    public const string AccountInfoPath = "/account-info/v3/details";

    public static async Task<HubSpotSaveResult> VerifyAndSaveAsync(IHubSpotHttp http, IHubSpotCredentialStore store, string? typedPortalId,
        string token, CancellationToken cancellationToken)
    {
        token = token.Trim();
        typedPortalId = typedPortalId?.Trim() ?? string.Empty;
        if (token.Length == 0 || (typedPortalId.Length > 0 && !typedPortalId.All(char.IsAsciiDigit)))
            return new(false, "Zadejte token (Portal ID je nepovinné, jen číslice).");

        string? portalId;
        try
        {
            var response = await http.SendAsync(HttpMethod.Get, AccountInfoPath, null, token, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is 401 or 403)
                return new(false, "HubSpot token odmítl. Nic se neuložilo.");
            if (response.StatusCode is < 200 or >= 300)
                return new(false, $"Portál se nepodařilo ověřit (HTTP {response.StatusCode}). Nic se neuložilo.");
            portalId = ReadPortalId(response.Body);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return new(false, "HubSpot teď není dostupný, portál nelze ověřit. Nic se neuložilo.");
        }

        if (portalId is null)
            return new(false, "HubSpot nevrátil číslo portálu. Nic se neuložilo.");
        if (typedPortalId.Length > 0 && typedPortalId != portalId)
            return new(false, $"Token patří k portálu {portalId}, ne {typedPortalId}. Nic se neuložilo.");

        store.Save(new HubSpotCredential(portalId, token));
        return new(true, $"Ověřeno: token patří k portálu {portalId}.");
    }

    private static string? ReadPortalId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("portalId", out var id))
                return null;
            return id.ValueKind switch
            {
                JsonValueKind.Number when id.TryGetInt64(out var n) && n > 0 => n.ToString(CultureInfo.InvariantCulture),
                JsonValueKind.String when id.GetString() is { Length: > 0 } s && s.All(char.IsAsciiDigit) => s,
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
