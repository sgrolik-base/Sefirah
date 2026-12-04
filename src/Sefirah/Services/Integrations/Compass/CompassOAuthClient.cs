using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sefirah.Services.Integrations.GoogleContacts;

namespace Sefirah.Services.Integrations.Compass;

/// <summary>
/// OAuth 2.1 sign-in to the Compass MCP server as a native public client: dynamic client registration (RFC 7591), PKCE S256 and a
/// loopback redirect (RFC 8252), the same pattern as <see cref="GoogleOAuthClient"/>. Endpoints come from Compass's published
/// metadata (<c>/.well-known/oauth-authorization-server</c>, read 2026-12-03). The client registers under its own name
/// "Sefirah"; it never presents itself as another application. The interactive part runs only from <see cref="ConnectAsync"/>.
/// The client id and refresh token live in the platform credential store, access tokens only in memory. Nothing is logged.
/// </summary>
public sealed partial class CompassOAuthClient(ISecretStore secrets, ICompassHttp http, TimeProvider time, IAuthorizationCodeReceiver receiver, IBrowserLauncher browser)
{
    public const string Issuer = "https://compass.basetools.cz";
    public const string AuthorizationEndpoint = Issuer + "/oauth/authorize";
    public const string TokenEndpoint = Issuer + "/oauth/token";
    public const string RegistrationEndpoint = Issuer + "/oauth/register";
    public const string RevocationEndpoint = Issuer + "/oauth/revoke";
    /// <summary>The protected resource (RFC 8707 <c>resource</c> parameter) and the MCP endpoint.</summary>
    public const string Resource = Issuer + "/api/mcp";
    public const string Scope = "kompas.read kompas.write offline_access";
    public const string ClientName = "Sefirah";
    public const string RefreshTokenKey = "Sefirah.Compass.RefreshToken";
    public const string ClientIdKey = "Sefirah.Compass.ClientId";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? accessToken;
    private DateTimeOffset accessTokenExpiresUtc;

    public bool IsAvailable => secrets.IsAvailable;

    public bool IsConnected => secrets.IsAvailable && !string.IsNullOrEmpty(secrets.Get(RefreshTokenKey)) && !string.IsNullOrEmpty(secrets.Get(ClientIdKey));

    public static Uri BuildAuthorizationUrl(string clientId, string redirectUri, string codeChallenge, string state)
    {
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = Scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = Resource,
        }.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{AuthorizationEndpoint}?{query}");
    }

    /// <summary>Interactive sign-in. Call only from an explicit user action (Settings → Připojit Compass).</summary>
    public async Task<ConnectResult> ConnectAsync(CancellationToken cancellationToken)
    {
        if (!secrets.IsAvailable) return new ConnectResult(ConnectStatus.NotConfigured);
        var redirectUri = receiver.RedirectUri;

        // A fresh registration per sign-in: the loopback port changes, and Compass's acceptance of a port wildcard is unverified.
        CompassHttpResponse registration;
        try
        {
            registration = await http.SendAsync(new CompassHttpRequest("POST", RegistrationEndpoint, JsonBody: JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["client_name"] = ClientName,
                ["redirect_uris"] = new[] { redirectUri },
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
                ["token_endpoint_auth_method"] = "none",
                ["scope"] = Scope,
            })), cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException)
        {
            await StopListenerAsync();
            return new ConnectResult(ConnectStatus.Failed, "REGISTER_TRANSPORT");
        }
        catch (OperationCanceledException)
        {
            await StopListenerAsync();
            throw;
        }
        if (registration.StatusCode is not (200 or 201))
        {
            await StopListenerAsync();
            return new ConnectResult(ConnectStatus.Failed, $"REGISTER_{registration.StatusCode}");
        }
        var clientId = ReadString(TryParse(registration.Body), "client_id");
        if (string.IsNullOrEmpty(clientId))
        {
            await StopListenerAsync();
            return new ConnectResult(ConnectStatus.Failed, "REGISTER_NO_CLIENT_ID");
        }

        var verifier = GoogleOAuthClient.CreateCodeVerifier();
        var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var url = BuildAuthorizationUrl(clientId, redirectUri, GoogleOAuthClient.CreateCodeChallenge(verifier), state);

        AuthorizationCallback callback;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SignInTimeout);
            var wait = receiver.WaitForCallbackAsync(url, timeout.Token);
            bool opened;
            try { opened = await browser.OpenAsync(url); }
            catch (Exception) { opened = false; }
            if (!opened)
            {
                timeout.Cancel();
                try { await wait; } catch (Exception) { /* cancelled listener */ }
                return new ConnectResult(ConnectStatus.Failed, "BROWSER");
            }
            callback = await wait;
        }
        catch (OperationCanceledException) { return new ConnectResult(ConnectStatus.Cancelled); }

        if (callback.Error is { } error)
            return error == "access_denied"
                ? new ConnectResult(ConnectStatus.Cancelled, "CONSENT_DENIED")
                : new ConnectResult(ConnectStatus.Failed, "AUTHORIZE_" + (ErrorCode().IsMatch(error) ? error.ToUpperInvariant() : "ERROR"));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(callback.State ?? ""), Encoding.UTF8.GetBytes(state)))
            return new ConnectResult(ConnectStatus.Failed, "STATE_MISMATCH");
        // Compass advertises authorization_response_iss_parameter_supported, so RFC 9207 §2.4 requires iss: missing or different = refuse.
        if (callback.Iss is null)
            return new ConnectResult(ConnectStatus.Failed, "MISSING_ISS");
        if (callback.Iss != Issuer)
            return new ConnectResult(ConnectStatus.Failed, "ISSUER_MISMATCH");
        if (string.IsNullOrEmpty(callback.Code)) return new ConnectResult(ConnectStatus.Failed, "NO_CODE");

        CompassHttpResponse response;
        try
        {
            response = await http.SendAsync(new CompassHttpRequest("POST", TokenEndpoint, Form: new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = callback.Code,
                ["redirect_uri"] = redirectUri,
                ["client_id"] = clientId,
                ["code_verifier"] = verifier,
                ["resource"] = Resource,
            }), cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException) { return new ConnectResult(ConnectStatus.Failed, "TOKEN_TRANSPORT"); }
        if (response.StatusCode != 200) return new ConnectResult(ConnectStatus.Failed, $"TOKEN_{response.StatusCode}");

        var json = TryParse(response.Body);
        var refresh = ReadString(json, "refresh_token");
        if (string.IsNullOrEmpty(refresh)) return new ConnectResult(ConnectStatus.Failed, "NO_REFRESH_TOKEN");
        await gate.WaitAsync(cancellationToken);
        try
        {
            secrets.Set(ClientIdKey, clientId);
            secrets.Set(RefreshTokenKey, refresh);
            CacheAccessToken(json);
        }
        finally { gate.Release(); }
        return new ConnectResult(ConnectStatus.Connected);
    }

    /// <summary>
    /// Reading <see cref="IAuthorizationCodeReceiver.RedirectUri"/> opens the loopback listener. When the sign-in ends before the browser
    /// step, a wait with an already-cancelled token closes it again instead of leaving 127.0.0.1 open until the next sign-in.
    /// </summary>
    private async Task StopListenerAsync()
    {
        try { await receiver.WaitForCallbackAsync(new Uri(AuthorizationEndpoint), new CancellationToken(canceled: true)); }
        catch (Exception) { /* cancelled listener */ }
    }

    /// <summary>Removes local credentials (always), then asks Compass once to revoke the refresh token (best effort, nothing logged).</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        string? refresh, clientId;
        await gate.WaitAsync(cancellationToken);
        try
        {
            accessToken = null;
            refresh = secrets.IsAvailable ? secrets.Get(RefreshTokenKey) : null;
            clientId = secrets.IsAvailable ? secrets.Get(ClientIdKey) : null;
            secrets.Remove(RefreshTokenKey);
            secrets.Remove(ClientIdKey);
        }
        finally { gate.Release(); }

        if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(clientId)) return;
        try
        {
            await http.SendAsync(new CompassHttpRequest("POST", RevocationEndpoint, Form: new Dictionary<string, string>
            {
                ["token"] = refresh,
                ["token_type_hint"] = "refresh_token",
                ["client_id"] = clientId,
            }), cancellationToken);
        }
        catch (Exception) { /* best effort; the user can also revoke in Compass → Moje tokeny → Připojené aplikace */ }
    }

    /// <summary>
    /// Valid access token, refreshing when needed. Throws <see cref="CompassReconnectRequiredException"/> when sign-in is needed and
    /// <see cref="CompassTokenUnavailableException"/> when the token endpoint fails otherwise (timeout, transport, 5xx, 429).
    /// </summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && accessToken is not null && time.GetUtcNow() < accessTokenExpiresUtc - ExpirySkew)
                return accessToken;

            accessToken = null;
            var refresh = secrets.IsAvailable ? secrets.Get(RefreshTokenKey) : null;
            var clientId = secrets.IsAvailable ? secrets.Get(ClientIdKey) : null;
            if (string.IsNullOrEmpty(refresh) || string.IsNullOrEmpty(clientId)) throw new CompassReconnectRequiredException();

            CompassHttpResponse response;
            try
            {
                response = await http.SendAsync(new CompassHttpRequest("POST", TokenEndpoint, Form: new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = refresh,
                    ["client_id"] = clientId,
                    ["resource"] = Resource,
                }), cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or HttpRequestException) { throw new CompassTokenUnavailableException(ex); }
            if (response.StatusCode is 400 or 401)
            {
                // invalid_grant: revoked, expired (30 days unused) or the user lost the MCP permission. Sign in again.
                secrets.Remove(RefreshTokenKey);
                throw new CompassReconnectRequiredException();
            }
            if (response.StatusCode != 200) throw new CompassTokenUnavailableException();

            var json = TryParse(response.Body);
            if (ReadString(json, "refresh_token") is { Length: > 0 } rotated)
                secrets.Set(RefreshTokenKey, rotated); // refresh token rotation (OAuth 2.1 public clients)
            CacheAccessToken(json);
            return accessToken ?? throw new CompassReconnectRequiredException();
        }
        finally { gate.Release(); }
    }

    private void CacheAccessToken(JsonNode? json)
    {
        var token = ReadString(json, "access_token");
        if (string.IsNullOrEmpty(token)) return;
        var seconds = json?["expires_in"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : 3600;
        accessToken = token;
        accessTokenExpiresUtc = time.GetUtcNow().AddSeconds(seconds);
    }

    private static string? ReadString(JsonNode? json, string name) =>
        json is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static JsonNode? TryParse(string body)
    {
        try { return JsonNode.Parse(body); }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex("^[a-z_]{1,40}$")]
    private static partial Regex ErrorCode();
}
