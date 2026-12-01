using Sefirah.Data.Models;

namespace Sefirah.Data.Contracts;

public interface IPhoneLineService
{
    CallingLineStatus LineStatus { get; }

    event EventHandler<CallingLineStatus>? LineStatusChanged;

    event EventHandler<IPhoneCall>? CallStateChanged;

    Task InitializeAsync();

    Task RefreshStateAsync(CancellationToken cancellationToken = default);

    Task<DialResult> DialAsync(string phoneNumber, CancellationToken cancellationToken = default, string? expectedDeviceId = null, string? expectedTransportId = null);
}
