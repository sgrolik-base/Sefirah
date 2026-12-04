using CommunityToolkit.WinUI;
using Sefirah.Data.AppDatabase.Models;
using Sefirah.Data.Items;
using Sefirah.Helpers;
using Sefirah.Utils;

namespace Sefirah.ViewModels.Settings;
public sealed partial class GeneralViewModel : BaseViewModel
{
    #region Services
    private readonly IUserSettingsService UserSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
    private readonly IAppThemeModeService AppThemeModeService = Ioc.Default.GetRequiredService<IAppThemeModeService>();
    private readonly IDeviceManager _deviceManager = Ioc.Default.GetRequiredService<IDeviceManager>();
    private readonly IAdbService AdbService = Ioc.Default.GetRequiredService<IAdbService>();
    private readonly ISftpFeature SftpFeature = Ioc.Default.GetRequiredService<ISftpFeature>();
    #endregion

    #region Properties
    // Language
    public ObservableCollection<AppLanguageItem> SupportedLanguages => AppLanguageHelper.SupportedLanguages;

    private int selectedAppLanguageIndex;
    public int SelectedAppLanguageIndex
    {
        get => selectedAppLanguageIndex;
        set
        {
            if (AppLanguageHelper.TryChange(value))
            {
                selectedAppLanguageIndex = value;
                OnPropertyChanged(nameof(SelectedAppLanguageIndex));
            }
        }
    }

    // Theme settings
    public Theme CurrentTheme
    {
        get => AppThemeModeService.Theme;
        set
        {
            if (value != AppThemeModeService.Theme)
            {
                AppThemeModeService.Theme = value;
                OnPropertyChanged();
            }
        }
    }

    public Dictionary<Theme, string> ThemeTypes { get; } = new()
    {
        { Theme.Default, "Default".GetLocalizedResource() },
        { Theme.Light, "ThemeLight/Content".GetLocalizedResource() },
        { Theme.Dark, "ThemeDark/Content".GetLocalizedResource() }
    };

    private string selectedThemeType;
    public string SelectedThemeType
    {
        get => selectedThemeType;
        set
        {
            if (SetProperty(ref selectedThemeType, value))
            {
                var newTheme = ThemeTypes.First(t => t.Value == value).Key;
                CurrentTheme = newTheme;
            }
        }
    }

    public BackdropMaterialType BackdropMaterial
    {
        get => AppThemeModeService.BackdropMaterial;
        set
        {
            if (value != AppThemeModeService.BackdropMaterial)
            {
                AppThemeModeService.BackdropMaterial = value;
                OnPropertyChanged();
            }
        }
    }

    public Dictionary<BackdropMaterialType, string> BackdropMaterialTypes { get; } = new()
    {
        { BackdropMaterialType.Acrylic, "BackdropMaterialAcrylic".GetLocalizedResource() },
        { BackdropMaterialType.Mica, "BackdropMaterialMica".GetLocalizedResource() }
    };

    private string selectedBackdropMaterial = string.Empty;
    public string SelectedBackdropMaterial
    {
        get => selectedBackdropMaterial;
        set
        {
            if (SetProperty(ref selectedBackdropMaterial, value))
                BackdropMaterial = BackdropMaterialTypes.First(t => t.Value == value).Key;
        }
    }

    public StartupOptions StartupOption
    {
        get => UserSettingsService.GeneralSettingsService.StartupOption;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.StartupOption)
            {
                UserSettingsService.GeneralSettingsService.StartupOption = value;
                // Update startup task when option changes
                _ = AppLifecycleHelper.HandleStartupTaskAsync(value != StartupOptions.Disabled);
                OnPropertyChanged();
            }
        }
    }

    public Dictionary<StartupOptions, string> StartupTypes { get; } = new()
    {
        { StartupOptions.Disabled, "StartupOptionDisabled/Content".GetLocalizedResource() },
        { StartupOptions.InTray, "StartupOptionSystemTray/Content".GetLocalizedResource() },
        { StartupOptions.Minimized, "StartupOptionMinimized/Content".GetLocalizedResource() },
        { StartupOptions.Maximized, "StartupOptionMaximized/Content".GetLocalizedResource() }
    };

    private string selectedStartupType;
    public string SelectedStartupType
    {
        get => selectedStartupType;
        set
        {
            if (SetProperty(ref selectedStartupType, value))
            {
                StartupOption = StartupTypes.First(t => t.Value == value).Key;
            }
        }
    }

    public Dictionary<StartScreen, string> StartScreenTypes { get; } = new()
    {
        { StartScreen.LastUsed, "Last used" },
        { StartScreen.CallsDialer, "Calls – dialer" },
        { StartScreen.CallsHistory, "Calls – history" },
        { StartScreen.Messages, "Messages" },
        { StartScreen.Apps, "Apps" },
        { StartScreen.Sales, "Sales" }
    };

    private string selectedStartScreen;
    public string SelectedStartScreen
    {
        get => selectedStartScreen;
        set
        {
            if (SetProperty(ref selectedStartScreen, value))
                UserSettingsService.GeneralSettingsService.StartScreen = StartScreenTypes.First(t => t.Value == value).Key;
        }
    }

    public bool AcceptCrmDialRequests
    {
        get => UserSettingsService.GeneralSettingsService.AcceptCrmDialRequests;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.AcceptCrmDialRequests)
            {
                UserSettingsService.GeneralSettingsService.AcceptCrmDialRequests = value;
                OnPropertyChanged();
            }
        }
    }

    public bool AutoDialTelLinks
    {
        get => UserSettingsService.GeneralSettingsService.AutoDialTelLinks;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.AutoDialTelLinks)
            {
                UserSettingsService.GeneralSettingsService.AutoDialTelLinks = value;
                OnPropertyChanged();
            }
        }
    }

    public bool ExportCallLog
    {
        get => UserSettingsService.GeneralSettingsService.ExportCallLog;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.ExportCallLog)
            {
                UserSettingsService.GeneralSettingsService.ExportCallLog = value;
                OnPropertyChanged();
            }
        }
    }

    public string CallLogExportFolder => CallLogExporter.ExportFolder;

    public bool SendCallEvents
    {
        get => UserSettingsService.GeneralSettingsService.SendCallEvents;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.SendCallEvents)
            {
                UserSettingsService.GeneralSettingsService.SendCallEvents = value;
                OnPropertyChanged();
            }
        }
    }

    public bool SwitchToSalesOnCalls
    {
        get => UserSettingsService.GeneralSettingsService.SwitchToSalesOnCalls;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.SwitchToSalesOnCalls)
            {
                UserSettingsService.GeneralSettingsService.SwitchToSalesOnCalls = value;
                OnPropertyChanged();
            }
        }
    }

    public string CallCockpitUrl
    {
        get => UserSettingsService.GeneralSettingsService.CallCockpitUrl;
        set
        {
            var url = value?.Trim() ?? string.Empty;
            if (url != UserSettingsService.GeneralSettingsService.CallCockpitUrl)
            {
                UserSettingsService.GeneralSettingsService.CallCockpitUrl = url;
                OnPropertyChanged();
            }
        }
    }

    public Dictionary<int, string> CallLogRetentionTypes { get; } = new()
    {
        { 0, "Keep (no purge)" },
        { 30, "30 days" },
        { 90, "90 days" },
        { 365, "365 days" }
    };

    private string selectedCallLogRetention;
    public string SelectedCallLogRetention
    {
        get => selectedCallLogRetention;
        set
        {
            // The ComboBox can push back null or an unmatched value; ignore anything that is not one of the options.
            if (value is null || !CallLogRetentionTypes.ContainsValue(value))
                return;
            if (SetProperty(ref selectedCallLogRetention, value))
                UserSettingsService.GeneralSettingsService.CallLogRetentionDays = CallLogRetentionTypes.First(t => t.Value == value).Key;
        }
    }

    // HubSpot call write (F10): off until a token is saved here. The token goes only to the platform credential store.
    private readonly Sefirah.Services.Integrations.HubSpot.IHubSpotCredentialStore hubSpotCredentials = Ioc.Default.GetRequiredService<Sefirah.Services.Integrations.HubSpot.IHubSpotCredentialStore>();

    public bool HubSpotSupported => hubSpotCredentials.IsSupported;

    private string hubSpotPortalId = string.Empty;
    public string HubSpotPortalId
    {
        get => hubSpotPortalId;
        set => SetProperty(ref hubSpotPortalId, value?.Trim() ?? string.Empty);
    }

    private string hubSpotToken = string.Empty;
    public string HubSpotToken
    {
        get => hubSpotToken;
        set => SetProperty(ref hubSpotToken, value ?? string.Empty);
    }

    private string? hubSpotMessage;
    public string HubSpotStatus
    {
        get
        {
            if (hubSpotMessage is not null)
                return hubSpotMessage;
            if (!hubSpotCredentials.IsSupported)
                return "V této verzi aplikace není zápis do HubSpotu dostupný.";
            return Ioc.Default.GetRequiredService<Sefirah.Services.Integrations.HubSpot.HubSpotCallSink>().State switch
            {
                Sefirah.Services.Integrations.HubSpot.HubSpotConnectionState.Ready => $"Připojeno k portálu {hubSpotCredentials.Get()?.PortalId}. Zápis proběhne jen po potvrzení návrhu u hovoru.",
                Sefirah.Services.Integrations.HubSpot.HubSpotConnectionState.NeedsReconnect => "HubSpot odmítl token. Zadejte nový.",
                _ => "Nepřipojeno – zápis hovorů do HubSpotu je vypnutý."
            };
        }
    }

    private bool savingHubSpot;

    // The portal id is read from HubSpot for the token (read-only account-info request); a typed value is only checked against it.
    public async void SaveHubSpot()
    {
        if (savingHubSpot)
            return;
        savingHubSpot = true;
        hubSpotMessage = "Ověřuji token u HubSpotu…";
        OnPropertyChanged(nameof(HubSpotStatus));
        var token = HubSpotToken;
        HubSpotToken = string.Empty;
        try
        {
            var result = await Sefirah.Services.Integrations.HubSpot.HubSpotAccountVerifier.VerifyAndSaveAsync(
                Ioc.Default.GetRequiredService<Sefirah.Services.Integrations.HubSpot.IHubSpotHttp>(), hubSpotCredentials, HubSpotPortalId, token, CancellationToken.None);
            hubSpotMessage = result.Saved ? null : result.Message;
            if (result.Saved)
                HubSpotPortalId = hubSpotCredentials.Get()?.PortalId ?? string.Empty;
        }
        catch (Exception ex)
        {
            Logger.LogWarning("HubSpot credential could not be stored ({Error})", ex.GetType().Name); // type only, never the token
            hubSpotMessage = "Token se nepodařilo uložit.";
        }
        finally
        {
            savingHubSpot = false;
            OnPropertyChanged(nameof(HubSpotStatus));
        }
    }

    public void DisconnectHubSpot()
    {
        hubSpotMessage = null;
        hubSpotCredentials.Clear();
        HubSpotToken = string.Empty;
        OnPropertyChanged(nameof(HubSpotStatus));
    }

    private LocalDeviceEntity? localDevice;

    private string _localDeviceName = string.Empty;
    public string LocalDeviceName
    {
        get => _localDeviceName;
        set
        {
            if (SetProperty(ref _localDeviceName, value) && !string.IsNullOrWhiteSpace(value))
            {
                Task.Run(() =>
                {
                    if (localDevice != null)
                    {
                        localDevice.DeviceName = value;
                        _deviceManager.UpdateLocalDevice(localDevice);
                    }
                });
            }
        }
    }

    public string ScrcpyPath
    {
        get => UserSettingsService.GeneralSettingsService.ScrcpyPath;
        set
        {
            UserSettingsService.GeneralSettingsService.ScrcpyPath = value;
            OnPropertyChanged();
        }
    }

    public string AdbPath
    {
        get => UserSettingsService.GeneralSettingsService.AdbPath;
        set
        {
            UserSettingsService.GeneralSettingsService.AdbPath = value;
            OnPropertyChanged();
            AdbService.StartAsync();
        }
    }

    public string ReceivedFilesPath
    {
        get => UserSettingsService.GeneralSettingsService.ReceivedFilesPath;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.ReceivedFilesPath)
            {
                UserSettingsService.GeneralSettingsService.ReceivedFilesPath = value;
                OnPropertyChanged();
            }
        }
    }

    public string RemoteStoragePath
    {
        get => UserSettingsService.GeneralSettingsService.RemoteStoragePath;
        set
        {
            // TODO : Delete the previous remote storage folder or move all the placeholders to the new location
            if (value != UserSettingsService.GeneralSettingsService.RemoteStoragePath)
            {
                UserSettingsService.GeneralSettingsService.RemoteStoragePath = value;
                OnPropertyChanged();
            }
        }
    }

    public StorageMountPreference StorageMountPreference
    {
        get => UserSettingsService.GeneralSettingsService.StorageMountPreference;
        set
        {
            if (value != UserSettingsService.GeneralSettingsService.StorageMountPreference)
            {
                UserSettingsService.GeneralSettingsService.StorageMountPreference = value;
                OnPropertyChanged();
            }
        }
    }

    public Dictionary<StorageMountPreference, string> StorageMountPreferenceTypes { get; } = new()
    {
        { StorageMountPreference.Auto, "Auto".GetLocalizedResource() },
        { StorageMountPreference.Gvfs, "GVfs".GetLocalizedResource() },
        { StorageMountPreference.Sshfs, "Sshfs".GetLocalizedResource() }
    };

    private string selectedStorageMountPreference = string.Empty;
    public string SelectedStorageMountPreference
    {
        get => selectedStorageMountPreference;
        set
        {
            if (SetProperty(ref selectedStorageMountPreference, value))
                StorageMountPreference = StorageMountPreferenceTypes.First(t => t.Value == value).Key;
        }
    }
    #endregion
    
    public GeneralViewModel()
    {
        selectedThemeType = ThemeTypes[CurrentTheme];
        selectedBackdropMaterial = BackdropMaterialTypes[BackdropMaterial];
        selectedStartupType = StartupTypes[StartupOption];
        selectedStartScreen = StartScreenTypes[UserSettingsService.GeneralSettingsService.StartScreen];
        selectedCallLogRetention = CallLogRetentionTypes[ExportRetention.Normalize(UserSettingsService.GeneralSettingsService.CallLogRetentionDays)];
        selectedStorageMountPreference = StorageMountPreferenceTypes[StorageMountPreference];
        selectedAppLanguageIndex = AppLanguageHelper.SupportedLanguages.IndexOf(AppLanguageHelper.PreferredLanguage);
        // Load initial local device name
        LoadLocalDeviceName();
    }

    [RelayCommand]
    private async Task RemoveAllStorageMounts()
    {
        await SftpFeature.RemoveAll();
    }

    private void LoadLocalDeviceName()
    {
        dispatcher.EnqueueAsync(async () =>
        {
            localDevice = await _deviceManager.GetLocalDeviceAsync();
            LocalDeviceName = localDevice.DeviceName;
        });
    }
}
