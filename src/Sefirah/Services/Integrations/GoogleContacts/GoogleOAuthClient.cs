using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>
/// OAuth 2.0 installed-app flow (PKCE S256 + loopback redirect) for Google People API.
/// The interactive sign-in runs only from <see cref="ConnectAsync"/>, i.e. an explicit user action.
/// The refresh token lives in the platform credential store; access tokens only in memory. Tokens are never logged.
/// </summary>
public sealed class GoogleOAuthClient(
    IGoogleContactsSettings settings,
    ISecretStore secrets,
    IGoogleHttp http,
    TimeProvider time,
    IAuthorizationCodeReceiver receiver,
    IBrowserLauncher browser)
{
    public const string RefreshTokenKey = "Sefirah.GoogleContacts.RefreshToken";
    public const string ClientSecretKey = "Sefirah.GoogleContacts.ClientSecret";
    public const string Scope = "https://www.googleapis.com/auth/contacts";
    public const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? accessToken;
    private DateTimeOffset accessTokenExpiresUtc;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(settings.GoogleContactsClientId) && secrets.IsAvailable;
    public bool IsConnected => secrets.IsAvailable && !string.IsNullOrEmpty(secrets.Get(RefreshTokenKey));

    /// <summary>Test seam: pretend a valid access token is cached.</summary>
    internal void SeedAccessToken(string token, DateTimeOffset expiresUtc)
    {
        accessToken = token;
        accessTokenExpiresUtc = expiresUtc;
    }

    public static string CreateCodeVerifier() => Base64Url(RandomNumberGenerator.GetBytes(48));

    public static string CreateCodeChallenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public Uri BuildAuthorizationUrl(string redirectUri, string codeChallenge, string state)
    {
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = settings.GoogleContactsClientId.Trim(),
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
        }.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{AuthorizationEndpoint}?{query}");
    }

    /// <summary>Interactive sign-in. Call only from an explicit user action (Settings → Připojit).</summary>
    /// <param name="clientSecret">Optional client secret typed by the user; stored (Credential Locker) only by this explicit action.</param>
    public async Task<ConnectResult> ConnectAsync(CancellationToken cancellationToken, string? clientSecret = null)
    {
        if (!IsConfigured) return new ConnectResult(ConnectStatus.NotConfigured);
        if (!string.IsNullOrWhiteSpace(clientSecret)) secrets.Set(ClientSecretKey, clientSecret.Trim());
        var verifier = CreateCodeVerifier();
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        var redirectUri = receiver.RedirectUri;
        var url = BuildAuthorizationUrl(redirectUri, CreateCodeChallenge(verifier), state);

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
                timeout.Cancel(); // stop the loopback listener
                try { await wait; } catch (Exception) { /* cancelled listener; observed so it does not leak */ }
                return new ConnectResult(ConnectStatus.Failed, "BROWSER");
            }
            callback = await wait;
        }
        catch (OperationCanceledException) { return new ConnectResult(ConnectStatus.Cancelled); }

        if (callback.Error is not null) return new ConnectResult(ConnectStatus.Cancelled, "CONSENT_DENIED");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(callback.State ?? ""), Encoding.UTF8.GetBytes(state)))
            return new ConnectResult(ConnectStatus.Failed, "STATE_MISMATCH");
        if (string.IsNullOrEmpty(callback.Code)) return new ConnectResult(ConnectStatus.Failed, "NO_CODE");

        var form = ClientForm();
        form["grant_type"] = "authorization_code";
        form["code"] = callback.Code;
        form["code_verifier"] = verifier;
        form["redirect_uri"] = redirectUri;
        GoogleHttpResponse response;
        try { response = await http.SendAsync(new GoogleHttpRequest("POST", TokenEndpoint, Form: form), cancellationToken); }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException) { return new ConnectResult(ConnectStatus.Failed, "TOKEN_TRANSPORT"); }
        if (response.StatusCode != 200) return new ConnectResult(ConnectStatus.Failed, $"TOKEN_{response.StatusCode}");

        var json = TryParse(response.Body);
        var refresh = json?["refresh_token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(refresh)) return new ConnectResult(ConnectStatus.Failed, "NO_REFRESH_TOKEN");
        secrets.Set(RefreshTokenKey, refresh);
        CacheAccessToken(json);
        return new ConnectResult(ConnectStatus.Connected);
    }

    /// <summary>
    /// Removes local credentials (always), then asks Google once to revoke the refresh token (best effort,
    /// no retry, nothing logged). If revocation fails the user can still revoke at myaccount.google.com/permissions.
    /// </summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        string? refresh;
        await gate.WaitAsync(cancellationToken);
        try
        {
            accessToken = null;
            refresh = secrets.IsAvailable ? secrets.Get(RefreshTokenKey) : null;
            secrets.Remove(RefreshTokenKey);
            secrets.Remove(ClientSecretKey);
        }
        finally { gate.Release(); }

        if (string.IsNullOrEmpty(refresh)) return;
        try
        {
            await http.SendAsync(new GoogleHttpRequest("POST", RevokeEndpoint,
                Form: new Dictionary<string, string> { ["token"] = refresh }), cancellationToken);
        }
        catch (Exception) { /* best effort: local copies are already gone */ }
    }

    /// <summary>Valid access token, refreshing if expired. Throws <see cref="ReconnectRequiredException"/> when sign-in is needed.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && accessToken is not null && time.GetUtcNow() < accessTokenExpiresUtc - ExpirySkew)
                return accessToken;

            accessToken = null;
            var refresh = secrets.IsAvailable ? secrets.Get(RefreshTokenKey) : null;
            if (string.IsNullOrEmpty(refresh)) throw new ReconnectRequiredException();

            var form = ClientForm();
            form["grant_type"] = "refresh_token";
            form["refresh_token"] = refresh;
            var response = await http.SendAsync(new GoogleHttpRequest("POST", TokenEndpoint, Form: form), cancellationToken);
            if (response.StatusCode is 400 or 401)
            {
                // invalid_grant / revoked consent: the stored token is useless, the user must sign in again.
                secrets.Remove(RefreshTokenKey);
                throw new ReconnectRequiredException();
            }
            if (response.StatusCode != 200) throw new HttpRequestException($"Token endpoint returned {response.StatusCode}.");

            var json = TryParse(response.Body);
            CacheAccessToken(json);
            return accessToken ?? throw new ReconnectRequiredException();
        }
        finally { gate.Release(); }
    }

    private Dictionary<string, string> ClientForm()
    {
        var form = new Dictionary<string, string> { ["client_id"] = settings.GoogleContactsClientId.Trim() };
        var secret = secrets.IsAvailable ? secrets.Get(ClientSecretKey) : null;
        if (!string.IsNullOrEmpty(secret)) form["client_secret"] = secret;
        return form;
    }

    private void CacheAccessToken(JsonNode? json)
    {
        var token = json?["access_token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(token)) return;
        var seconds = json?["expires_in"]?.GetValue<int>() ?? 3600;
        accessToken = token;
        accessTokenExpiresUtc = time.GetUtcNow().AddSeconds(seconds);
    }

    private static JsonNode? TryParse(string body)
    {
        try { return JsonNode.Parse(body); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
