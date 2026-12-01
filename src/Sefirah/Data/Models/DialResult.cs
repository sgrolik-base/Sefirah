namespace Sefirah.Data.Models;

public enum DialOutcome { Submitted, NoDevice, NoTransport, NoLine, Unsupported, Cancelled, ApiError }
public sealed record DialResult(DialOutcome Outcome, string Message, string? Code = null)
{
    public bool WasSubmitted => Outcome == DialOutcome.Submitted;
}
