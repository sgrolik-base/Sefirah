using System.Runtime.InteropServices;
using Sefirah.Services.Integrations.HubSpot;
using Windows.Security.Credentials;

namespace Sefirah.Platforms.Windows.Services;

/// <summary>
/// HubSpot token in the Windows Credential Locker (PasswordVault, per user + app). UserName = portal id, Password = token.
/// Empty by default, so the HubSpot write is off until the user saves a token in Settings. The token is never logged.
/// </summary>
public sealed class HubSpotCredentialStore : IHubSpotCredentialStore
{
    private const string Resource = "Sefirah.HubSpot";
    private readonly object sync = new();
    private bool loaded;
    private HubSpotCredential? cached;

    public bool IsSupported => true;

    public HubSpotCredential? Get()
    {
        lock (sync)
        {
            if (loaded)
                return cached;
            try
            {
                var stored = new PasswordVault().FindAllByResource(Resource).FirstOrDefault();
                if (stored is not null)
                {
                    stored.RetrievePassword();
                    cached = new HubSpotCredential(stored.UserName, stored.Password);
                }
            }
            catch (COMException)
            {
                cached = null; // FindAllByResource throws when nothing is stored
            }
            loaded = true;
            return cached;
        }
    }

    public void Save(HubSpotCredential credential)
    {
        lock (sync)
        {
            RemoveAll();
            new PasswordVault().Add(new PasswordCredential(Resource, credential.PortalId, credential.AccessToken));
            cached = credential;
            loaded = true;
        }
    }

    public void Clear()
    {
        lock (sync)
        {
            RemoveAll();
            cached = null;
            loaded = true;
        }
    }

    private static void RemoveAll()
    {
        var vault = new PasswordVault();
        try
        {
            foreach (var credential in vault.FindAllByResource(Resource))
                vault.Remove(credential);
        }
        catch (COMException)
        {
            // nothing stored
        }
    }
}
