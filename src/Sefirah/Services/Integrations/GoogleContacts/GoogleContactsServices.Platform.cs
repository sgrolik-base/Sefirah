using Sefirah.Services.Settings;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>App wiring for Google Contacts (not compiled into LogicChecks; tests use fakes).</summary>
public static class GoogleContactsServiceCollectionExtensions
{
    public static IServiceCollection AddGoogleContacts(this IServiceCollection services) => services
        .AddSingleton<IGoogleContactsSettings>(sp => (GeneralSettingsService)sp.GetRequiredService<IGeneralSettingsService>())
#if WINDOWS
        .AddSingleton<ISecretStore, PasswordVaultSecretStore>()
#else
        .AddSingleton<ISecretStore, UnavailableSecretStore>()
#endif
        .AddSingleton<IGoogleHttp, HttpClientGoogleHttp>()
        .AddSingleton<IContactLedgerStore>(_ => new JsonContactLedgerFile(Path.Combine(ApplicationData.Current.LocalFolder.Path, "google-contacts-ledger.json")))
        .AddSingleton<IAuthorizationCodeReceiver, LoopbackAuthorizationReceiver>()
        .AddSingleton<IBrowserLauncher, SystemBrowserLauncher>()
        .AddSingleton(sp => new GoogleOAuthClient(
            sp.GetRequiredService<IGoogleContactsSettings>(), sp.GetRequiredService<ISecretStore>(), sp.GetRequiredService<IGoogleHttp>(),
            TimeProvider.System, sp.GetRequiredService<IAuthorizationCodeReceiver>(), sp.GetRequiredService<IBrowserLauncher>()))
        .AddSingleton(sp => new GooglePeopleContactsService(
            sp.GetRequiredService<IGoogleContactsSettings>(), sp.GetRequiredService<GoogleOAuthClient>(), sp.GetRequiredService<IGoogleHttp>(),
            sp.GetRequiredService<IContactLedgerStore>(), TimeProvider.System))
        .AddSingleton<IContactsDirectory>(sp => sp.GetRequiredService<GooglePeopleContactsService>());
}

#if WINDOWS
/// <summary>Windows Credential Locker. Values are never logged.</summary>
public sealed class PasswordVaultSecretStore : ISecretStore
{
    private const string Resource = "Sefirah.GoogleContacts";
    public bool IsAvailable => true;

    public string? Get(string key)
    {
        try
        {
            var credential = new Windows.Security.Credentials.PasswordVault().Retrieve(Resource, key);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch (Exception) { return null; }
    }

    public void Set(string key, string value)
    {
        Remove(key);
        new Windows.Security.Credentials.PasswordVault().Add(new Windows.Security.Credentials.PasswordCredential(Resource, key, value));
    }

    public void Remove(string key)
    {
        try
        {
            var vault = new Windows.Security.Credentials.PasswordVault();
            vault.Remove(vault.Retrieve(Resource, key));
        }
        catch (Exception) { }
    }
}
#endif

/// <summary>May throw (e.g. LaunchUriAsync failure); <see cref="GoogleOAuthClient.ConnectAsync"/> handles it.</summary>
public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    public async Task<bool> OpenAsync(Uri uri) => await Windows.System.Launcher.LaunchUriAsync(uri);
}
