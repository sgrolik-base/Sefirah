using Sefirah.Data.Models;
namespace Sefirah.Services;

/// <summary>Maps transport boundary outcomes without retrying a submitted call.</summary>
public static class DialSubmission
{
    public static async Task<DialResult> ExecuteAsync(bool hasDevice, bool hasTransport, bool hasLine, Func<Task<bool>> submit, Func<Task<bool>>? after, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!hasDevice) return new(DialOutcome.NoDevice, "No active phone.");
            if (!hasTransport) return new(DialOutcome.NoTransport, "Phone transport is unavailable.");
            if (!hasLine) return new(DialOutcome.NoLine, "No dialable phone line.");
            token.ThrowIfCancellationRequested();
            if (!await submit()) return new(DialOutcome.ApiError, "Phone API returned no call.", "NULL_CALL");
        }
        catch (OperationCanceledException) { return new(DialOutcome.Cancelled, "Dial cancelled."); }
        catch (Exception ex) { return new(DialOutcome.ApiError, "Phone API failed.", ex.HResult.ToString("X8")); }
        try
        {
            if (after is not null && !await after())
                return new(DialOutcome.Submitted, "Call submitted; audio routing failed.", "AUDIO_ROUTING_FAILED");
            return new(DialOutcome.Submitted, "Call submitted to phone.");
        }
        catch (Exception ex)
        {
            return new(DialOutcome.Submitted, "Call submitted; audio routing or call tracking failed.", ex.HResult.ToString("X8"));
        }
    }
}
