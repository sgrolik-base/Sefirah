using Sefirah.Data.Models;

namespace Sefirah.Platforms.Desktop.Services;

public sealed class PhoneLineService : IPhoneLineService
{
    public CallingLineStatus LineStatus => CallingLineStatus.NotSupported;

    public event EventHandler<CallingLineStatus>? LineStatusChanged;

    public event EventHandler<IPhoneCall>? CallStateChanged;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task RefreshStateAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<DialResult> DialAsync(string phoneNumber, CancellationToken cancellationToken = default, string? expectedDeviceId = null, string? expectedTransportId = null) =>
        Task.FromResult(cancellationToken.IsCancellationRequested ? new DialResult(DialOutcome.Cancelled, "Dial cancelled.") : new DialResult(DialOutcome.Unsupported, "Calling is not supported on this platform."));
}
