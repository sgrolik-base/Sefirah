using Sefirah.Data.Models;

namespace Sefirah.Services;

public enum ExternalDialStatus { None, AwaitingDevice, Cancelled, Expired, Submitting, Submitted, Failed, Prefilled, Rejected }

public sealed class ExternalDialCoordinator(TimeProvider clock, Func<string, string?, string?, CancellationToken, Task<DialResult>> dial)
{
    private readonly object gate = new();
    private readonly HashSet<string> seen = [];
    private string? number;
    private string? device;
    private string? transport;
    private long started;
    private TimeSpan remaining;
    private bool switchedDuringSubmission;
    public bool RejectedDuringSubmission { get; private set; }
    public DialResult? Result { get; private set; }
    public bool IsBusy => Status is ExternalDialStatus.AwaitingDevice or ExternalDialStatus.Submitting;
    private CancellationTokenSource? pending;
    public ExternalDialStatus Status { get; private set; }
    public event Action? Changed;

    public bool HasSeen(string id)
    {
        lock (gate) return seen.Contains(id);
    }

    /// <param name="expiresAt">Absolute expiry of a DialRequest; the wait for a device never runs past it.</param>
    public bool Request(string id, string number, string? device, string? transport, bool autoDial, bool ready, TimeSpan? queuedFor = null, DateTimeOffset? expiresAt = null)
    {
        lock (gate)
        {
            if (!seen.Add(id) || IsBusy) return false;
            this.number = number;
            this.device = device;
            this.transport = transport;
            Result = null;
            switchedDuringSubmission = false;
            RejectedDuringSubmission = false;
            if (!autoDial) { SetStatus(ExternalDialStatus.Prefilled); return true; }
            remaining = TimeSpan.FromSeconds(60) - (queuedFor > TimeSpan.Zero ? queuedFor.Value : TimeSpan.Zero);
            if (expiresAt is { } deadline && deadline - clock.GetUtcNow() is var untilExpiry && untilExpiry < remaining) remaining = untilExpiry;
            if (remaining <= TimeSpan.Zero) { SetStatus(ExternalDialStatus.Expired); return true; }
            started = clock.GetTimestamp();
            pending = new CancellationTokenSource();
            SetStatus(ExternalDialStatus.AwaitingDevice);
            _ = ExpireAsync(pending);
            if (ready) StartLocked(device, transport);
            return true;
        }
    }

    public void RejectActivation(ExternalActivation activation)
    {
        if (!activation.IsRejection) return;
        lock (gate)
        {
            if (Status == ExternalDialStatus.Submitting)
            {
                RejectedDuringSubmission = true;
                Changed?.Invoke();
                return;
            }
            pending?.Cancel();
            Result = null;
            SetStatus(ExternalDialStatus.Rejected);
        }
    }
    public void NumberEdited() => Cancel();
    public void Cancel()
    {
        lock (gate)
        {
            if (Status != ExternalDialStatus.AwaitingDevice) return;
            pending?.Cancel();
            SetStatus(ExternalDialStatus.Cancelled);
        }
    }
    public void DeviceChanged(string? currentDevice)
    {
        lock (gate)
        {
            if (Status == ExternalDialStatus.AwaitingDevice)
            {
                if (device is null) device = currentDevice;
                else if (device != currentDevice) Cancel();
            }
            else if (device != currentDevice && Status == ExternalDialStatus.Submitting)
                switchedDuringSubmission = true;
            else if (device != currentDevice && (Status is ExternalDialStatus.Submitted or ExternalDialStatus.Failed) && Result is not null && !switchedDuringSubmission)
            {
                switchedDuringSubmission = true;
                Result = Result with { Message = $"Result for previous phone: {Result.Message}" };
                Changed?.Invoke();
            }
        }
    }
    public void DeviceReady(string? currentDevice, string? currentTransport)
    {
        lock (gate) StartLocked(currentDevice, currentTransport);
    }
    private void StartLocked(string? currentDevice, string? currentTransport)
    {
        if (Status != ExternalDialStatus.AwaitingDevice || currentDevice is null) return;
        if (clock.GetElapsedTime(started) >= remaining) { pending?.Cancel(); SetStatus(ExternalDialStatus.Expired); return; }
        if (device is not null && device != currentDevice) { Cancel(); return; }
        if (transport is not null && !string.Equals(transport, currentTransport, StringComparison.OrdinalIgnoreCase)) { Cancel(); return; }
        device ??= currentDevice;
        transport ??= currentTransport;
        pending!.Cancel();
        SetStatus(ExternalDialStatus.Submitting);
        _ = SubmitAsync(number!);
    }
    private async Task ExpireAsync(CancellationTokenSource token)
    {
        try { await Task.Delay(remaining, clock, token.Token); }
        catch (OperationCanceledException) { return; }
        lock (gate)
            if (ReferenceEquals(pending, token) && Status == ExternalDialStatus.AwaitingDevice) SetStatus(ExternalDialStatus.Expired);
    }
    private async Task SubmitAsync(string target)
    {
        DialResult result;
        try { result = await dial(target, device, transport, CancellationToken.None); }
        catch (Exception ex) { result = new(DialOutcome.ApiError, "Phone API failed.", ex.HResult.ToString("X8")); }
        lock (gate)
        {
            if (switchedDuringSubmission) result = result with { Message = $"Result for previous phone: {result.Message}" };
            if (RejectedDuringSubmission) result = result with { Message = $"New link rejected. Previous call: {result.Message}" };
            Result = result;
            SetStatus(result.WasSubmitted ? ExternalDialStatus.Submitted : ExternalDialStatus.Failed);
        }
    }
    private void SetStatus(ExternalDialStatus status) { Status = status; Changed?.Invoke(); }
}
