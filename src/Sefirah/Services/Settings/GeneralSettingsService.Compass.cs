using Sefirah.Services.Integrations.Compass;

namespace Sefirah.Services.Settings;

// Separate partial file to keep merges with other settings changes simple.
internal sealed partial class GeneralSettingsService : ICompassSettings
{
    /// <summary>Off by default; nothing is searched in or written to Compass until the user enables it and signs in.</summary>
    public bool CompassWriteBackEnabled
    {
        get => Get(false);
        set => Set(value);
    }
}
