namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>
/// Saves client contacts to an external address book. Draft-and-confirm only: <see cref="PrepareDraftAsync"/>
/// never writes; <see cref="ConfirmCreateAsync"/> is called only after the user saw the draft and confirmed it.
/// </summary>
public interface IContactsDirectory
{
    bool IsEnabled { get; }
    bool IsConnected { get; }
    /// <summary>Raised when enable/client ID/connection state changed (settings, connect, disconnect).</summary>
    event EventHandler? AvailabilityChanged;
    Task<DraftResult> PrepareDraftAsync(ContactContext context, CancellationToken cancellationToken);
    Task<SaveResult> ConfirmCreateAsync(ContactDraft draft, CancellationToken cancellationToken);
    /// <summary>
    /// User checked the address book after an uncertain create and found nothing; allows one new attempt.
    /// <paramref name="pendingKey"/> is the <c>PendingKey</c> of the Uncertain result shown to the user (survives restarts).
    /// </summary>
    void ReleaseUncertain(string pendingKey);
    /// <summary>Deletes a contact only if this app created it.</summary>
    Task<UndoResult> UndoAsync(string resourceName, CancellationToken cancellationToken);
}

/// <summary>User settings; the feature is off and has no client ID until the user configures it.</summary>
public interface IGoogleContactsSettings
{
    bool GoogleContactsEnabled { get; set; }
    string GoogleContactsClientId { get; set; }
}

/// <summary>Platform credential store (Windows PasswordVault). Values are never logged.</summary>
public interface ISecretStore
{
    bool IsAvailable { get; }
    string? Get(string key);
    void Set(string key, string value);
    void Remove(string key);
}

/// <summary>Secret store for platforms without a credential locker: Google sign-in stays unavailable.</summary>
public sealed class UnavailableSecretStore : ISecretStore
{
    public bool IsAvailable => false;
    public string? Get(string key) => null;
    public void Set(string key, string value) => throw new PlatformNotSupportedException("No secure credential store on this platform.");
    public void Remove(string key) { }
}

public interface IContactLedgerStore
{
    IReadOnlyList<ContactLedgerEntry> Load();
    void Save(IReadOnlyList<ContactLedgerEntry> entries);
}

/// <summary>HTTP seam so tests never reach Google. Timeouts surface as <see cref="TimeoutException"/>.</summary>
public interface IGoogleHttp
{
    Task<GoogleHttpResponse> SendAsync(GoogleHttpRequest request, CancellationToken cancellationToken);
}

public interface IBrowserLauncher
{
    Task<bool> OpenAsync(Uri uri);
}

/// <summary>Loopback redirect receiver for the installed-app OAuth flow.</summary>
public interface IAuthorizationCodeReceiver
{
    string RedirectUri { get; }
    Task<AuthorizationCallback> WaitForCallbackAsync(Uri authorizationUrl, CancellationToken cancellationToken);
}
