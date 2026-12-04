using Sefirah.Actions;

namespace Sefirah.Data.Contracts;

public interface IGeneralSettingsService : IBaseSettingsService, INotifyPropertyChanged
{
    /// <summary>
    /// Gets or sets the startup option for the application.
    /// </summary>
    StartupOptions StartupOption { get; set; }

    /// <summary>
    /// Gets or sets the screen shown when the main window opens.
    /// </summary>
    StartScreen StartScreen { get; set; }

    /// <summary>
    /// Gets or sets whether a tel: link starts the call right away instead of only filling the dialer.
    /// </summary>
    bool AutoDialTelLinks { get; set; }

    /// <summary>
    /// Gets or sets whether sefirah:dial requests (HubSpot/Compass context) are accepted. Off by default.
    /// </summary>
    bool AcceptCrmDialRequests { get; set; }

    /// <summary>
    /// Ids of accepted DialRequests with their expiry ("id:expUnix|..."), kept at most 5 minutes so a replay cannot dial after a restart.
    /// </summary>
    string RecentDialRequests { get; set; }

    /// <summary>
    /// Gets or sets whether the call history is exported to Documents\Sefirah\call-log.json/.csv.
    /// </summary>
    bool ExportCallLog { get; set; }

    /// <summary>
    /// Gets or sets whether call events (dial, ringing, active, ended) are sent to the local Call Cockpit.
    /// </summary>
    bool SendCallEvents { get; set; }

    /// <summary>
    /// Gets or sets the Call Cockpit endpoint (only http://127.0.0.1 or http://localhost is used).
    /// </summary>
    string CallCockpitUrl { get; set; }

    /// <summary>
    /// Gets or sets whether Sefirah switches to the Sales tab when a call starts ringing or dialing.
    /// </summary>
    bool SwitchToSalesOnCalls { get; set; }

    /// <summary>
    /// Gets or sets how many days of call history the export and finished (Done/Failed) outbox entries keep. 0 = keep (no purge).
    /// </summary>
    int CallLogRetentionDays { get; set; }

    /// <summary>
    /// Gets or sets the theme for the application.
    /// </summary>
    Theme Theme { get; set; }

    BackdropMaterialType BackdropMaterial { get; set; }

    /// <summary>
    /// Gets or sets the path for scrcpy.
    /// </summary>
    string ScrcpyPath { get; set; }

    /// <summary>
    /// Gets or sets the path for adb.
    /// </summary>
    string AdbPath { get; set; }

    /// <summary>
    /// Gets or sets the path for remote storage.
    /// </summary>
    string RemoteStoragePath { get; set; }

    /// <summary>
    /// Gets or sets the path for received files.
    /// </summary>
    string ReceivedFilesPath { get; set; }

    /// <summary>
    /// Gets or sets how device storage is mounted over SFTP on Linux (GVfs vs sshfs).
    /// </summary>
    StorageMountPreference StorageMountPreference { get; set; }

    /// <summary>
    /// Gets the list of custom actions.
    /// </summary>
    List<ActionItem> Actions { get; }

    /// <summary>
    /// Gets or sets whether the built-in default actions still need to be added to the catalog.
    /// Cleared once they have been (or once an existing catalog was found).
    /// </summary>
    bool AddDefaultActions { get; set; }

    /// <summary>
    /// Replaces the full actions list (e.g. after reordering).
    /// </summary>
    void SetActions(IEnumerable<ActionItem> actions);

    /// <summary>
    /// Adds a new action to the settings.
    /// </summary>
    void AddAction(ActionItem action);

    /// <summary>
    /// Updates an existing action in the settings.
    /// </summary>
    void UpdateAction(ActionItem action);

    /// <summary>
    /// Removes an action from the settings.
    /// </summary>
    void RemoveAction(ActionItem action);
}
