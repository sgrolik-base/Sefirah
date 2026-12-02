using System.Net.Http;

namespace Sefirah.Services.Integrations.HubSpot;

/// <summary>Raw HubSpot response. <see cref="RetryAfter"/> is the parsed <c>Retry-After</c> header, if any.</summary>
public sealed record HubSpotHttpResponse(int StatusCode, string Body, TimeSpan? RetryAfter = null);

/// <summary>
/// Thin HTTP seam over https://api.hubapi.com so tests can use a fake. Implementations must never log the token or the body
/// (both may contain secrets or personal data). A timeout or transport failure is thrown, not mapped to a status code.
/// </summary>
public interface IHubSpotHttp
{
    Task<HubSpotHttpResponse> SendAsync(HttpMethod method, string path, string? jsonBody, string accessToken, CancellationToken cancellationToken);
}

/// <summary>Private-app or OAuth access token for one portal. <see cref="ToString"/> never prints the token.</summary>
public sealed record HubSpotCredential(string PortalId, string AccessToken)
{
    public override string ToString() => $"HubSpotCredential {{ PortalId = {PortalId}, AccessToken = *** }}";
}

/// <summary>Platform credential store (Windows: PasswordVault). Empty until the user configures HubSpot, so the feature is off by default.</summary>
public interface IHubSpotCredentialStore
{
    bool IsSupported { get; }
    HubSpotCredential? Get();
    void Save(HubSpotCredential credential);
    void Clear();
}

public enum HubSpotConnectionState { NotConfigured, Ready, NeedsReconnect }
