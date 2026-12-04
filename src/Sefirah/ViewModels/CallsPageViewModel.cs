using Sefirah.Services;
using Sefirah.Services.Integrations;
using CommunityToolkit.WinUI;
using Sefirah.Data.AppDatabase.Repository;
using Sefirah.Data.Models;
using Sefirah.Dialogs;
using Sefirah.Utils;
using Windows.System;

namespace Sefirah.ViewModels;

public sealed partial class CallsPageViewModel : BaseViewModel
{
    #region Services
    private readonly IPhoneLineService phoneLineService = Ioc.Default.GetRequiredService<IPhoneLineService>();
    private readonly IBluetoothPairingService bluetoothPairingService = Ioc.Default.GetRequiredService<IBluetoothPairingService>();
    private readonly IDeviceManager deviceManager = Ioc.Default.GetRequiredService<IDeviceManager>();
    private readonly CallLogRepository callLogRepository = Ioc.Default.GetRequiredService<CallLogRepository>();
    private readonly ContactRepository contactRepository = Ioc.Default.GetRequiredService<ContactRepository>();
    private readonly ContactContextStore contactContextStore = Ioc.Default.GetRequiredService<ContactContextStore>();
    #endregion

    public ObservableCollection<CallLog> CallLogs { get; } = [];

    #region Properties

    public PairedDevice? ActiveDevice => deviceManager.ActiveDevice;
    public bool ShowCallLogEmpty => !IsLoadingCallLogs && CallLogs.Count == 0;
    public bool ShowCallLogList => !IsLoadingCallLogs && CallLogs.Count > 0;

    [ObservableProperty]
    public partial bool ShowCallingUnsupportedPanel { get; set; }

    [ObservableProperty]
    public partial bool ShowBluetoothPairingPanel { get; set; }

    [ObservableProperty]
    public partial bool ShowDialer { get; set; }

    [ObservableProperty]
    public partial bool ShowBluetoothEnablePanel { get; set; }

    [ObservableProperty]
    public partial bool ShowBluetoothAdapterNotFoundPanel { get; set; }

    [ObservableProperty]
    public partial bool IsCallingSetupError { get; set; }

    [ObservableProperty] 
    public partial string PhoneNumber { get; set; }

    partial void OnPhoneNumberChanged(string oldValue, string newValue)
    {
        externalCoordinator?.NumberEdited();
        UpdateContactContext(newValue);
        if (string.IsNullOrEmpty(newValue) || ActiveDevice is null)
        {
            DialContact = null;
            return;
        }

        DialContact = contactRepository.LookupContact(ActiveDevice.Id, newValue);
    }

    [ObservableProperty]
    public partial CallLog? SelectedCallLog { get; set; }

    [ObservableProperty]
    public partial Contact? DialContact { get; set; }

    private bool isLoadingCallLogs;
    public bool IsLoadingCallLogs
    {
        get => isLoadingCallLogs;
        private set
        {
            if (SetProperty(ref isLoadingCallLogs, value))
            {
                OnPropertyChanged(nameof(ShowCallLogEmpty));
                OnPropertyChanged(nameof(ShowCallLogList));
            }
        }
    }

    #endregion

    public CallsPageViewModel()
    {
        PhoneNumber = string.Empty;
        deviceManager.ActiveDeviceChanged += OnActiveDeviceChanged;
        phoneLineService.LineStatusChanged += OnLineStatusChanged;
        externalCoordinator.Changed += OnExternalDialStatusChanged;
        callLogRepository.CallLogUpdated += OnCallLogUpdated;
        LoadCallLogs();
        ApplyCallingLineStatus(phoneLineService.LineStatus);
    }


    private void OnLineStatusChanged(object? sender, CallingLineStatus status)
    {
        App.MainWindow.DispatcherQueue.EnqueueAsync(() => ApplyCallingLineStatus(status));
    }

    private void OnActiveDeviceChanged(object? sender, PairedDevice? activeDevice)
    {
        externalCoordinator.DeviceChanged(activeDevice?.Id);
        App.MainWindow.DispatcherQueue.EnqueueAsync(() => 
        {
            OnPropertyChanged(nameof(ActiveDevice));
            LoadCallLogs();
            ClearDialContactVisual();
        });
    }


    private void ClearDialContactVisual()
    {
        DialContact = null;
    }

    private void OnCallLogUpdated(object? sender, (string deviceId, CallLog callLog) args)
    {
        var (deviceId, callLog) = args;
        if (!string.Equals(deviceManager.ActiveDevice?.Id, deviceId, StringComparison.Ordinal)) return;

        App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            var existing = CallLogs.FirstOrDefault(log => log.CallLogId == callLog.CallLogId);
            if (existing is not null)
            {
                var existingIndex = CallLogs.IndexOf(existing);
                CallLogs.RemoveAt(existingIndex);
                InsertOrdered(callLog);
                ScheduleCallLogExport();
                return;
            }

            InsertOrdered(callLog);
            ScheduleCallLogExport();

            OnPropertyChanged(nameof(ShowCallLogEmpty));
            OnPropertyChanged(nameof(ShowCallLogList));
        });
    }

    private CancellationTokenSource? exportDelay;

    /// <summary>Exports the call history a moment after the last change (call-log syncs arrive in bursts).</summary>
    private async void ScheduleCallLogExport()
    {
        exportDelay?.Cancel();
        var cts = exportDelay = new CancellationTokenSource();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
            var settings = Ioc.Default.GetRequiredService<IUserSettingsService>().GeneralSettingsService;
            var retentionDays = ExportRetention.Normalize(settings.CallLogRetentionDays);
            if (retentionDays > 0)
            {
                // Explicit retention only: purges export files (all of them when export is off, stale ones otherwise) and old
                // Done outbox entries. Each step is isolated so a locked file never skips the export below.
                var exportEnabled = settings.ExportCallLog;
                try
                {
                    await Task.Run(() => ExportRetention.PurgeExportFiles(CallLogExporter.ExportFolder, retentionDays, DateTimeOffset.UtcNow, exportEnabled));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warn("Call history export retention purge failed", ex);
                }
                try
                {
                    await Ioc.Default.GetRequiredService<CallOutbox>().PurgeDoneAsync(retentionDays);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Warn("Call outbox retention purge failed", ex);
                }
                try
                {
                    // After the outbox purge: confirmations of purged calls lose number, name and note.
                    Ioc.Default.GetRequiredService<CallWriteService>().PurgeConfirmations(retentionDays);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallWriteStoreException)
                {
                    Logger.Warn("Call write confirmations retention purge failed", ex);
                }
                try
                {
                    await Ioc.Default.GetRequiredService<Sefirah.Services.Integrations.Compass.CompassCallService>().PurgeAsync(retentionDays);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CallWriteStoreException)
                {
                    Logger.Warn("Compass write retention purge failed", ex);
                }
            }

            if (!settings.ExportCallLog)
                return;

            var snapshot = CallLogs.ToList();
            var deviceName = ActiveDevice?.Name ?? string.Empty;
            await Task.Run(() => CallLogExporter.ExportAsync(deviceName, snapshot, retentionDays));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn("Call log export failed", ex);
        }
    }

    private async void LoadCallLogs()
    {
        SelectedCallLog = null;
        if (ActiveDevice is null)
        {
            CallLogs.Clear();
            return;
        }

        try
        {
            IsLoadingCallLogs = true;
            var logs = await callLogRepository.GetCallLogsAsync(ActiveDevice.Id);
            CallLogs.Clear();
            CallLogs.AddRange(logs);
            ScheduleCallLogExport();
        }
        finally
        {
            IsLoadingCallLogs = false;
        }
    }

    private void InsertOrdered(CallLog callLog)
    {
        var index = 0;
        while (index < CallLogs.Count && CallLogs[index].TimestampMillis >= callLog.TimestampMillis)
        {
            index++;
        }

        CallLogs.Insert(index, callLog);
    }

    private void ApplyCallingLineStatus(CallingLineStatus status)
    {
        if (ActiveDevice is null) return;

        ShowBluetoothEnablePanel = false;
        ShowBluetoothAdapterNotFoundPanel = false;
        ShowBluetoothPairingPanel = false;
        ShowDialer = false;
        IsCallingSetupError = false;
        ShowCallingUnsupportedPanel = false;

        switch (status)
        {
            case CallingLineStatus.NotSupported:
                ShowCallingUnsupportedPanel = true;
                break;
            case CallingLineStatus.BluetoothAdapterNotFound:
                ShowBluetoothAdapterNotFoundPanel = true;
                break;
            case CallingLineStatus.BluetoothAdapterOff:
                ShowBluetoothEnablePanel = true;
                ShowBluetoothPairingPanel = false;
                break;

            case CallingLineStatus.NotLinked:
            case CallingLineStatus.DeviceNotPaired:
            case CallingLineStatus.TransportMissing:
                ShowBluetoothEnablePanel = false;
                ShowBluetoothPairingPanel = true;
                break;

            case CallingLineStatus.RegistrationAccessDenied:
                IsCallingSetupError = true;
                break;

            case CallingLineStatus.Ready:
                ShowDialer = true;
                externalCoordinator.DeviceReady(ActiveDevice?.Id, ActiveDevice?.CallsTransportDeviceId);
                break;
        }
    }


    public List<Contact> SearchContacts(string? searchText, int take = 5)
    {
        if (string.IsNullOrWhiteSpace(searchText) || ActiveDevice is null) return [];
        return contactRepository.SearchContacts(ActiveDevice.Id, searchText, take);
    }

    public List<Contact> GetAllContacts() =>
        ActiveDevice is null ? [] : contactRepository.GetAllContacts(ActiveDevice.Id);

    public void ApplyContactToDialer(Contact contact)
    {
        PhoneNumber = contact.Address;
        DialContact = contact;
    }

    public void ApplySearchQueryAsNumber(string? query)
    {
        var q = PhoneNumberUtils.CleanDialInput(query);
        if (string.IsNullOrEmpty(q)) return;

        ClearDialContactVisual();
        PhoneNumber = q;
    }

    /// <summary>Raised when a tel: link prefilled the dialer, so the page can show it in narrow layout.</summary>
    public event EventHandler? ExternalDialPrepared;
    private bool externalDialPending;

    private bool manualDialInProgress;
    public bool IsDialRequestBusy => manualDialInProgress || externalCoordinator.IsBusy;
    private bool displayExternalDialStatus;
    private ExternalDialCoordinator? externalCoordinatorField;
    private ExternalDialCoordinator externalCoordinator => externalCoordinatorField ??= new ExternalDialCoordinator(
        TimeProvider.System, (number, device, transport, token) => phoneLineService.DialAsync(number, token, device, transport));

    [ObservableProperty]
    public partial string DialStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanCancelExternalDial { get; set; }

    public void PrepareExternalDial(string requestId, string number, bool dialImmediately, TimeSpan? queuedFor = null, DialRequestV1? dialRequest = null, DateTimeOffset? expiresAt = null)
    {
        if (externalCoordinator.IsBusy || manualDialInProgress)
        {
            DialStatus = "Another call request is already in progress.";
            RequestShowDialer();
            return;
        }
        // A request id that was already handled changes nothing: not the number, not the shown context.
        if (externalCoordinator.HasSeen(requestId))
        {
            ShowExternalDialMessage("Tento požadavek už byl zpracován; číslo ani kontakt se nemění a hovor se znovu nevytáčí.");
            return;
        }
        ClearDialContactContext();
        PhoneNumber = number;
        UpdateContactContext(number);
        RequestShowDialer();
        if (dialImmediately && phoneLineService.LineStatus == CallingLineStatus.NotSupported)
        {
            displayExternalDialStatus = false;
            CanCancelExternalDial = false;
            DialStatus = FormatDialResult(new DialResult(DialOutcome.Unsupported, "Calling is not supported on this platform."));
            return;
        }
        displayExternalDialStatus = true;
        if (!externalCoordinator.Request(requestId, number, ActiveDevice?.Id,
            ActiveDevice?.CallsTransportDeviceId, dialImmediately, ShowDialer, queuedFor, expiresAt))
        {
            CanCancelExternalDial = false;
            DialStatus = "Tento požadavek už byl zpracován; hovor se znovu nevytáčí.";
            return;
        }
        // Context from an accepted request wins over older context for the same number (shown as unverified).
        if (dialRequest is not null)
        {
            contactContextStore.Remember(dialRequest);
            UpdateContactContext(number);
            RefreshDialContactContext(number);
        }
    }

    [ObservableProperty]
    public partial string ContactContextLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasContactContext { get; set; }

    [ObservableProperty]
    public partial bool CanOpenContactInCrm { get; set; }

    [ObservableProperty]
    public partial bool HasContactContextChoice { get; set; }

    public ObservableCollection<ContactContext> ContactContextCandidates { get; } = [];

    /// <summary>Stored context for a typed number is only offered as a choice; none means number only.</summary>
    private void UpdateContactContext(string? number)
    {
        var current = contactContextStore.Current;
        if (current is null || !PhoneNumberUtils.IsMatch(current.Number, number))
        {
            var resolution = contactContextStore.Resolve(number);
            ContactContextCandidates.Clear();
            if (resolution.Match != ContactContextMatch.None)
                foreach (var candidate in resolution.Candidates) ContactContextCandidates.Add(candidate);
        }
        else
        {
            ContactContextCandidates.Clear();
        }
        ShowContactContext(contactContextStore.Current);
    }

    public void ChooseContactContext(ContactContext? context)
    {
        if (context is null || !contactContextStore.Choose(context)) return;
        ContactContextCandidates.Clear();
        ShowContactContext(context);
        RefreshDialContactContext(PhoneNumber);
    }

    private void ShowContactContext(ContactContext? context)
    {
        HasContactContextChoice = ContactContextCandidates.Count > 0;
        HasContactContext = context is not null;
        ContactContextLabel = context?.Label ?? string.Empty;
        CanOpenContactInCrm = context is not null && contactContextStore.GetOpenUrl(context) is not null;
    }

    /// <summary>Opens the record only through an allowlisted https URL, re-checked at click time.</summary>
    public async Task OpenContactInCrmAsync()
    {
        if (contactContextStore.Current is not { } context || contactContextStore.GetOpenUrl(context) is not { } url) return;
        try { await Launcher.LaunchUriAsync(url); }
        catch (Exception ex) { Logger.Warn("Unable to open CRM record", ex); }
    }

    private async void OnExternalDialStatusChanged()
    {
        try
        {
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (!displayExternalDialStatus) return;
                var coordinator = externalCoordinator;
                CanCancelExternalDial = coordinator.Status == ExternalDialStatus.AwaitingDevice;
                DialStatus = coordinator.Status switch
                {
                    ExternalDialStatus.AwaitingDevice => "Waiting for phone (up to 60 seconds).",
                    ExternalDialStatus.Cancelled => "Call request cancelled.",
                    ExternalDialStatus.Expired => "Call request expired; no call was submitted.",
                    ExternalDialStatus.Submitting => coordinator.RejectedDuringSubmission ? "New link rejected; previous call is still being submitted." : "Submitting call to phone...",
                    ExternalDialStatus.Prefilled => "Number ready to dial.",
                    ExternalDialStatus.Rejected => "External link rejected: unsupported or invalid target.",
                    ExternalDialStatus.Submitted or ExternalDialStatus.Failed => FormatDialResult(coordinator.Result),
                    _ => string.Empty
                };
            });
        }
        catch (Exception ex) { Logger.Warn("Unable to update call status", ex); }
    }

    public void ShowInvalidExternalDial(ExternalActivation activation)
    {
        if (manualDialInProgress)
        {
            DialStatus = "New link rejected; previous call is still being submitted.";
            RequestShowDialer();
            return;
        }
        displayExternalDialStatus = true;
        externalCoordinator.RejectActivation(activation);
        RequestShowDialer();
    }
    private static string FormatDialResult(DialResult? result) => result is null ? "Call result unavailable." :
        $"{result.Outcome}: {result.Message}{(result.Code is null ? "" : $" ({result.Code})")}";

    public void CancelExternalDial() => externalCoordinator.Cancel();

    public void ShowExternalDialMessage(string message)
    {
        if (externalCoordinator.IsBusy || manualDialInProgress) return;
        displayExternalDialStatus = false;
        CanCancelExternalDial = false;
        DialStatus = message;
        RequestShowDialer();
    }
    /// <summary>Asks the page to show the dialer pane (matters in narrow layout).</summary>
    public void RequestShowDialer()
    {
        externalDialPending = true;
        ExternalDialPrepared?.Invoke(this, EventArgs.Empty);
    }

    public bool ConsumeExternalDialPending()
    {
        var pending = externalDialPending;
        externalDialPending = false;
        return pending;
    }

    public async Task RetryCallingSetupAsync()
    {
        await phoneLineService.RefreshStateAsync();
    }

    public async Task EnableBluetoothAsync()
    {
        if (!await bluetoothPairingService.TryEnableBluetoothAsync()) return;

        //await bluetoothPairingService.RefreshAsync();
    }

    public async Task DialAsync()
    {
        var number = PhoneNumberUtils.CleanDialInput(PhoneNumber);
        if (string.IsNullOrEmpty(number)) return;

        await SubmitManualDialAsync(number);
    }

    private async Task SubmitManualDialAsync(string number, bool fromHistory = false)
    {
        if (fromHistory) RequestShowDialer();
        if (manualDialInProgress || externalCoordinator.IsBusy)
        {
            DialStatus = "Another call request is already in progress.";
            return;
        }
        manualDialInProgress = true;
        displayExternalDialStatus = false;
        CanCancelExternalDial = false;
        if (fromHistory)
        {
            ClearDialContactVisual();
            PhoneNumber = number;
        }
        // A new dial: the previous person's Google context is dropped unless the dialer shows a context for this number
        // (e.g. a prefilled DialRequest dialed with the Dial button).
        RefreshDialContactContext(number);
        try { DialStatus = FormatDialResult(await phoneLineService.DialAsync(number)); }
        catch (Exception ex) { DialStatus = $"ApiError: Phone API failed. ({ex.HResult:X8})"; }
        finally { manualDialInProgress = false; }
    }
    public void ToggleSelectingCallLog(CallLog callLog)
    {
        if (SelectedCallLog == callLog)
        {
            callLog.IsSelected = false;
            SelectedCallLog = null;
        }
        else
        {
            SelectedCallLog?.IsSelected = false;
            SelectedCallLog = null;
            callLog.IsSelected = true;
            SelectedCallLog = callLog;
        }
    }

    public async Task DialSelectedCallLogAsync(CallLog callLog)
    {
        var number = callLog.CallContact.Address;
        if (string.IsNullOrWhiteSpace(number)) return;

        await SubmitManualDialAsync(number, fromHistory: true);
    }

    [RelayCommand]
    private void AppendDialKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        ClearDialContactVisual();
        PhoneNumber += key;
    }

    [RelayCommand]
    private void RemoveLastDialDigit()
    {
        if (PhoneNumber.Length == 0) return;
        ClearDialContactVisual();
        PhoneNumber = PhoneNumber[..^1];
    }

    [RelayCommand]
    private void ClearDial()
    {
        ClearDialContactVisual();
        PhoneNumber = string.Empty;
    }

    [RelayCommand]
    private async Task BeginPairBluetoothAsync()
    {
        var root = App.MainWindow.Content?.XamlRoot;
        if (root is null || ActiveDevice is null) return;

        if (!bluetoothPairingService.IsBluetoothRadioOn && !await bluetoothPairingService.TryEnableBluetoothAsync())
        {
            Logger.Warn("Bluetooth is unavailable or could not be turned on.");
            return;
        }

        var setupDialog = new BluetoothSetupDialog(ActiveDevice) { XamlRoot = root };
        await setupDialog.ShowAsync();
    }

}
