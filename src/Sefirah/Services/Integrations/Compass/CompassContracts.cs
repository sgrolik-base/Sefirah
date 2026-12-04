namespace Sefirah.Services.Integrations.Compass;

/// <summary>One HTTP request to compass.basetools.cz. <see cref="ToString"/> never prints the token or the body.</summary>
public sealed record CompassHttpRequest(
    string Method,
    string Url,
    string? BearerToken = null,
    string? JsonBody = null,
    IReadOnlyDictionary<string, string>? Form = null,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    public override string ToString() => $"{Method} {Url}";
}

/// <param name="SessionId">The <c>Mcp-Session-Id</c> response header, if any.</param>
public sealed record CompassHttpResponse(int StatusCode, string Body, string? ContentType = null, TimeSpan? RetryAfter = null, string? SessionId = null);

/// <summary>
/// HTTP seam so tests never reach Compass. Implementations never log tokens or bodies (both may hold secrets or personal data).
/// A timeout surfaces as <see cref="TimeoutException"/>, a transport failure as <see cref="System.Net.Http.HttpRequestException"/>.
/// </summary>
public interface ICompassHttp
{
    Task<CompassHttpResponse> SendAsync(CompassHttpRequest request, CancellationToken cancellationToken);
}

/// <summary>User setting; off by default, so nothing is ever sent to Compass until the user turns it on and signs in.</summary>
public interface ICompassSettings
{
    bool CompassWriteBackEnabled { get; set; }
}

public enum CompassConnectionState { Disabled, NotConnected, Ready, NeedsReconnect }

/// <summary>A Compass client the call can be logged to. <see cref="CompanyId"/> is the HubSpot company id Compass uses.</summary>
/// <param name="Detail">UI-only hint from the search (domain, matched account); never sent.</param>
public sealed record CompassClient(string CompanyId, string Name, string? Detail = null);

/// <summary>Compass sign-in is needed again (no refresh token, or Compass refused it).</summary>
public sealed class CompassReconnectRequiredException() : Exception("Compass sign-in required.");

/// <summary>
/// The token endpoint could not issue an access token (timeout, transport failure, 5xx, 429). Thrown only before a tool request or
/// after one Compass refused with 401, so no tool call has run: a write is deferred, never treated as possibly committed.
/// </summary>
public sealed class CompassTokenUnavailableException(Exception? inner = null) : Exception("Compass token endpoint unavailable.", inner);
