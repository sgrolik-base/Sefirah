using Sefirah.Services.Integrations.HubSpot;

namespace Sefirah.Platforms.Desktop.Services;

/// <summary>No platform credential store is wired for the desktop (Skia) build, so the HubSpot write stays unavailable there.</summary>
public sealed class HubSpotCredentialStore : IHubSpotCredentialStore
{
    public bool IsSupported => false;

    public HubSpotCredential? Get() => null;

    public void Save(HubSpotCredential credential) =>
        throw new NotSupportedException("HubSpot credentials can only be stored in the Windows build.");

    public void Clear()
    {
    }
}
