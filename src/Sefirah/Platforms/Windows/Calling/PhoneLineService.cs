using Sefirah.Services;
using System.Collections.Concurrent;
using Sefirah.Data.AppDatabase.Repository;
using Sefirah.Data.Models;
using Sefirah.Platforms.Windows.Bluetooth;
using Sefirah.Platforms.Windows.Utilities;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace Sefirah.Platforms.Windows.Calling;

public sealed class PhoneLineService(
    ILogger logger,
    BluetoothRadioManager bluetoothRadioManager,
    IDeviceManager deviceManager,
    DeviceRepository deviceRepository) : IPhoneLineService
{
    private const string ContainerIdKey = "System.Devices.ContainerId";
    private const string BluetoothDeviceAddressKey = "System.DeviceInterface.Bluetooth.DeviceAddress";

    private readonly ConcurrentDictionary<string, DeviceInformation> pltDeviceById = new();
    private readonly ConcurrentDictionary<Guid, PhoneLine> phoneLinesByLineId = new();

    private DeviceWatcher? pltDeviceWatcher;
    private WatcherRecovery<PhoneLineWatcher>? watcherRecovery;
    private int initialized;
    private CancellationTokenSource? refreshCts;

    private PairedDevice? ActiveDevice => deviceManager.ActiveDevice;
    private string? ActiveTransportId => ActiveDevice?.CallsTransportDeviceId;
    private readonly bool supportsCallControl = CallingFeatureUtils.SupportsCallControlApis();

    public CallingLineStatus LineStatus { get; private set; } = CallingLineStatus.NotLinked;

    public event EventHandler<CallingLineStatus>? LineStatusChanged;
    public event EventHandler<IPhoneCall>? CallStateChanged;

    public async Task InitializeAsync()
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        var contractOk = CallingFeatureUtils.IsBluetoothCallingSupportedByPlatform();
        if (!contractOk)
            logger.Warn("CallsPhoneContract v5 not present on this OS.");

        var transportApisOk = CallingFeatureUtils.TryUnlockPhoneLineTransportDeviceAPIs(logger);
        if (!transportApisOk)
            logger.Warn("Phone line transport LAF not unlocked.");

        var callingSupported = contractOk && transportApisOk;
        if (!callingSupported)
        {
            SetLineStatus(CallingLineStatus.NotSupported);
            return;
        }

        if (!supportsCallControl)
            logger.Info("CallsPhoneContract v6 not present");

        if (!await bluetoothRadioManager.RefreshAsync())
        {
            SetLineStatus(CallingLineStatus.BluetoothAdapterNotFound);
            return;
        }

        deviceManager.ActiveDeviceChanged += OnActiveDeviceChanged;
        bluetoothRadioManager.RadioStateChanged += OnBluetoothRadioStateChanged;

        try
        {
            pltDeviceWatcher = DeviceInformation.CreateWatcher(PhoneLineTransportDevice.GetDeviceSelector(), [BluetoothDeviceAddressKey]);
            pltDeviceWatcher.Added += OnPltDeviceAdded;
            pltDeviceWatcher.Removed += OnPltDeviceRemoved;
            pltDeviceWatcher.Updated += OnPltDeviceUpdated;
            pltDeviceWatcher.Start();
            logger.Debug("Phone line transport watcher started");
        }
        catch (Exception ex)
        {
            logger.Error("Error creating phone line transport watcher", ex);
        }

        await StartPhoneLineWatcherAsync();

        if (supportsCallControl)
            PhoneCallManager.CallStateChanged += OnCallStateChanged;

        _ = RefreshStateAsync();
    }

    private async Task StartPhoneLineWatcherAsync()
    {
        watcherRecovery = new WatcherRecovery<PhoneLineWatcher>(
            async () => (await PhoneCallManager.RequestStoreAsync()).RequestLineWatcher(),
            watcher =>
            {
                watcher.LineAdded += OnPhoneLineAdded;
                watcher.LineRemoved += OnPhoneLineRemoved;
                watcher.LineUpdated += OnPhoneLineUpdated;
                watcher.Stopped += OnPhoneLineWatcherStopped;
            },
            watcher =>
            {
                watcher.LineAdded -= OnPhoneLineAdded;
                watcher.LineRemoved -= OnPhoneLineRemoved;
                watcher.LineUpdated -= OnPhoneLineUpdated;
                watcher.Stopped -= OnPhoneLineWatcherStopped;
            },
            watcher => watcher.Start(),
            async _ => await RefreshStateAsync(),
            ex => logger.Error("Failed to start PhoneLine watcher", ex),
            maxRecoveries: 3);
        await watcherRecovery.StartAsync();
    }

    private async void OnPhoneLineUpdated(PhoneLineWatcher sender, PhoneLineWatcherEventArgs args)
    {
        if (watcherRecovery?.IsCurrent(sender) != true) return;
        var line = await PhoneLine.FromIdAsync(args.LineId);
        if (line is null || watcherRecovery?.IsCurrent(sender) != true) return;

        logger.Debug($"PhoneLine updated {args.LineId} (DisplayName={line.DisplayName})");
        if (watcherRecovery?.RunIfCurrent(sender, () => phoneLinesByLineId[args.LineId] = line) != true) return;
        await RefreshStateAsync();
        if (supportsCallControl)
            CheckActiveCalls(line, sender);
    }

    private async void OnPhoneLineWatcherStopped(PhoneLineWatcher sender, object args)
    {
        if (watcherRecovery?.IsCurrent(sender) != true) return;
        logger.Warn("PhoneLine watcher stopped; attempting bounded recovery");
        await watcherRecovery.StoppedAsync(sender, () =>
        {
            phoneLinesByLineId.Clear();
            SetLineStatus(CallingLineStatus.NotLinked);
        });
    }

    private async void OnPhoneLineAdded(PhoneLineWatcher sender, PhoneLineWatcherEventArgs args)
    {
        if (watcherRecovery?.IsCurrent(sender) != true) return;
        var line = await PhoneLine.FromIdAsync(args.LineId);
        if (line is null || watcherRecovery?.IsCurrent(sender) != true) return;

        logger.Debug($"PhoneLine added/updated {args.LineId} (DisplayName={line.DisplayName})");
        if (watcherRecovery?.RunIfCurrent(sender, () => phoneLinesByLineId[args.LineId] = line) != true) return;
        await RefreshStateAsync();
        if (supportsCallControl)
            CheckActiveCalls(line, sender);
    }

    private async void OnPhoneLineRemoved(PhoneLineWatcher sender, PhoneLineWatcherEventArgs args)
    {
        if (watcherRecovery?.IsCurrent(sender) != true) return;
        logger.Debug($"PhoneLine removed {args.LineId}");
        if (watcherRecovery?.RunIfCurrent(sender, () => phoneLinesByLineId.TryRemove(args.LineId, out _)) != true) return;
        await RefreshStateAsync();
    }

    private void OnCallStateChanged(object? sender, object e) => CheckActiveCalls();

    private async void CheckActiveCalls(PhoneLine line, PhoneLineWatcher watcher)
    {
        try
        {
            var result = await line.GetAllActivePhoneCallsAsync();
            foreach (var activeCall in result.AllActivePhoneCalls)
            {
                if (string.IsNullOrEmpty(line.TransportDeviceId))
                    continue;

                watcherRecovery?.RunIfCurrent(watcher, () => CallStateChanged?.Invoke(this, new PhoneCall(activeCall, line.TransportDeviceId)));
            }
        }
        catch (Exception ex)
        {
            logger.Error($"Failed to read active calls for line {line.Id}", ex);
        }
    }

    private async void CheckActiveCalls()
    {
        var watcher = watcherRecovery?.Snapshot;
        if (watcher is null) return;
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (lineId, line) in phoneLinesByLineId)
        {
            try
            {
                var result = await line.GetAllActivePhoneCallsAsync();
                foreach (var activeCall in result.AllActivePhoneCalls)
                {
                    if (seenCallIds.Add(activeCall.CallId))
                    {
                        if (string.IsNullOrEmpty(line.TransportDeviceId))
                            continue;

                        watcherRecovery?.RunIfCurrent(watcher, () => CallStateChanged?.Invoke(this, new PhoneCall(activeCall, line.TransportDeviceId)));
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error($"Failed to read active calls for line {lineId}", ex);
            }
        }
    }

    public async Task<DialResult> DialAsync(string phoneNumber, CancellationToken cancellationToken = default, string? expectedDeviceId = null, string? expectedTransportId = null)
    {
        var device = ActiveDevice;
        var transport = device?.CallsTransportDeviceId;
        if (expectedDeviceId is not null && expectedDeviceId != device?.Id)
            return new(DialOutcome.Cancelled, "The active phone changed.");
        if (expectedTransportId is not null && !string.Equals(expectedTransportId, transport, StringComparison.OrdinalIgnoreCase))
            return new(DialOutcome.Cancelled, "The phone transport changed.");
        var line = string.IsNullOrEmpty(transport) ? null : FindLineByTransport(transport);
        global::Windows.ApplicationModel.Calls.PhoneCall? phoneCall = null;
        return await DialSubmission.ExecuteAsync(device is not null, !string.IsNullOrEmpty(transport), line is not null,
            async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ActiveDevice?.Id != device?.Id || ActiveTransportId != transport)
                    throw new OperationCanceledException();
                if (!supportsCallControl) { line!.Dial(phoneNumber, phoneNumber); return true; }
                var result = await line!.DialWithResultAsync(phoneNumber, phoneNumber);
                phoneCall = result?.DialedCall;
                return phoneCall is not null;
            },
            async () =>
            {
                if (phoneCall is null) return true;
                PhoneCallOperationStatus audioStatus;
                try { audioStatus = await phoneCall.ChangeAudioDeviceAsync(PhoneCallAudioDevice.LocalDevice); }
                finally { CallStateChanged?.Invoke(this, new PhoneCall(phoneCall, transport!)); }
                return audioStatus == PhoneCallOperationStatus.Succeeded;
            }, cancellationToken);
    }
    private async void OnActiveDeviceChanged(object? sender, PairedDevice? device)
    {
        refreshCts?.Cancel();
        refreshCts?.Dispose();
        refreshCts = new CancellationTokenSource();
        var ct = refreshCts.Token;

        try
        {
            await RefreshStateAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    public async Task RefreshStateAsync(CancellationToken cancellationToken = default)
    {
        var watcher = watcherRecovery?.Snapshot;
        if (bluetoothRadioManager.RadioState is not RadioState.On)
        {
            SetLineStatus(CallingLineStatus.BluetoothAdapterOff);
            return;
        }

        var device = ActiveDevice;
        if (device is null)
        {
            return;
        }

        var transportId = device.CallsTransportDeviceId;

        if (string.IsNullOrWhiteSpace(transportId))
        {
            if (!TryFindTransport(device.BluetoothAddress, device.Name, out transportId))
            {
                SetLineStatus(CallingLineStatus.DeviceNotPaired);
                return;
            }
            await SaveTransportIdAsync(device, transportId);
        }

        var status = await ConnectTransportAsync(transportId, cancellationToken);
        watcherRecovery?.RunIfCurrent(watcher, () => SetLineStatus(watcher is null ? CallingLineStatus.NotLinked : status));
    }

    private async Task<CallingLineStatus> ConnectTransportAsync(string transportDeviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(transportDeviceId)) return CallingLineStatus.NotLinked;

        try
        {
            var pltDevice = PhoneLineTransportDevice.FromId(transportDeviceId);
            if (pltDevice is null)
            {
                logger.Debug($"phoneline was null for {transportDeviceId}");
                return CallingLineStatus.TransportMissing;
            }

            var access = await pltDevice.RequestAccessAsync();
            cancellationToken.ThrowIfCancellationRequested();
            if (access is not DeviceAccessStatus.Allowed)
            {
                logger.Debug($"Access not allowed for {transportDeviceId}: {access}");
                return CallingLineStatus.RegistrationAccessDenied;
            }

            if (!pltDevice.IsRegistered())
                pltDevice.RegisterApp();

            if (!pltDevice.IsRegistered())
            {
                logger.Warn($"Registration failed for {transportDeviceId} — another app may own this line.");
                return CallingLineStatus.RegistrationAccessDenied;
            }

            if (!await pltDevice.ConnectAsync())
            {
                logger.Warn($"ConnectAsync returned false for {transportDeviceId}");
                return CallingLineStatus.NotLinked;
            }

            var line = FindLineByTransport(transportDeviceId);
            if (line is null)
            {
                logger.Debug($"No dialable PhoneLine for transport {transportDeviceId}");
                return CallingLineStatus.NotLinked;
            }

            return CallingLineStatus.Ready;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.Warn($"ConnectTransportAsync failed for {transportDeviceId}", ex);
            return CallingLineStatus.NotLinked;
        }
    }

    private void SetLineStatus(CallingLineStatus status)
    {
        LineStatus = status;
        LineStatusChanged?.Invoke(this, status);
    }

    private async void OnBluetoothRadioStateChanged(RadioState radioState)
    {
        await RefreshStateAsync();
    }

    private async void OnPltDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        logger.Debug($"PLT watcher added transport {args.Id} (Name={args.Name})");
        pltDeviceById[args.Id] = args;
        await RefreshStateAsync();
    }

    private async void OnPltDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (pltDeviceById.TryGetValue(args.Id, out var deviceInfo))
        {
            deviceInfo.Update(args);
            logger.Debug($"PLT watcher updated transport {args.Id}");
            await RefreshStateAsync();
        }
    }

    private async void OnPltDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        logger.Debug($"PLT watcher removed transport {args.Id}");
        pltDeviceById.TryRemove(args.Id, out _);

        await RefreshStateAsync();
    }

    private async Task SaveTransportIdAsync(PairedDevice device, string? transportId)
    {
        device.CallsTransportDeviceId = transportId;

        var entity = await deviceRepository.GetPairedDevice(device.Id).ConfigureAwait(false);
        if (entity is null) return;
        entity.CallsTransportDeviceId = transportId;
        deviceRepository.AddOrUpdateRemoteDevice(entity);
    }

    private PhoneLine? FindLineByTransport(string transportDeviceId) =>
        phoneLinesByLineId.Values.Where(p => p.CanDial).FirstOrDefault(pl => string.Equals(pl.TransportDeviceId, transportDeviceId, StringComparison.OrdinalIgnoreCase));

    private bool TryFindTransport(string? btAddress, string deviceName, out string transportId)
    {
        if (TryFindTransportByBluetoothAddress(btAddress, out transportId))
        {
            return true;
        }

        if (TryFindTransportByName(deviceName, out transportId))
        {
            return true;
        }

        return false;
    }

    private bool TryFindTransportByBluetoothAddress(string? bluetoothAddress, out string transportId)
    {
        transportId = string.Empty;
        if (string.IsNullOrWhiteSpace(bluetoothAddress))
            return false;

        var matches = pltDeviceById.Values
            .Where(d => DoBluetoothCallingAddressesMatch(d, bluetoothAddress))
            .Select(d => d.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (matches.Length == 1)
        {
            transportId = matches[0];
            return true;
        }

        return false;
    }

    private bool TryFindTransportByName(string deviceName, out string transportId)
    {
        transportId = string.Empty;

        var byWatcher = pltDeviceById.Values
            .Where(d => IsNameMatch(deviceName, d.Name))
            .Select(d => d.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (byWatcher.Length == 1)
        {
            transportId = byWatcher[0];
            return true;
        }

        var byPhoneLine = phoneLinesByLineId.Values
            .Where(line => IsNameMatch(deviceName, line.DisplayName))
            .Select(line => line.TransportDeviceId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (byPhoneLine.Length == 1)
        {
            transportId = byPhoneLine[0];
            return true;
        }

        return false;
    }

    // Phone-line transport watcher entries expose the Bluetooth MAC on the interface key, while AEP
    // address can be null in this watcher context. Use the interface address for transport matching.
    private static bool DoBluetoothCallingAddressesMatch(DeviceInformation incomingDeviceInformation, string bluetoothAddress)
    {
        var normalizedStoredAddress = bluetoothAddress.Replace(":", string.Empty);
        if (incomingDeviceInformation.Properties.TryGetValue(BluetoothDeviceAddressKey, out var value) && value is string incomingBluetoothAddress)
        {
            return string.Equals(normalizedStoredAddress, incomingBluetoothAddress, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }


    private static bool IsNameMatch(string target, string? candidate) =>
        !string.IsNullOrEmpty(candidate) &&
        string.Equals(target.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase);
}
