using Sefirah.Data.Models;
using Sefirah.Services;

static class DialSubmissionChecks
{
    public static async Task Run(Action<string, bool> check)
    {
        var noDevice = await DialSubmission.ExecuteAsync(false, false, false, () => Task.FromResult(true), null, default);
        check("no device outcome", noDevice.Outcome == DialOutcome.NoDevice);
        var noTransport = await DialSubmission.ExecuteAsync(true, false, false, () => Task.FromResult(true), null, default);
        check("no transport outcome", noTransport.Outcome == DialOutcome.NoTransport);
        var noLine = await DialSubmission.ExecuteAsync(true, true, false, () => Task.FromResult(true), null, default);
        check("no line outcome", noLine.Outcome == DialOutcome.NoLine);
        var nullCall = await DialSubmission.ExecuteAsync(true, true, true, () => Task.FromResult(false), null, default);
        check("null call outcome", nullCall.Outcome == DialOutcome.ApiError && nullCall.Code == "NULL_CALL");
        var failure = await DialSubmission.ExecuteAsync(true, true, true, () => throw new InvalidOperationException(), null, default);
        check("API exception outcome", failure.Outcome == DialOutcome.ApiError);
        var cancelled = await DialSubmission.ExecuteAsync(true, true, true, () => Task.FromResult(true), null, new CancellationToken(true));
        check("cancelled outcome", cancelled.Outcome == DialOutcome.Cancelled);
        var audio = await DialSubmission.ExecuteAsync(true, true, true, () => Task.FromResult(true), () => throw new InvalidOperationException(), default);
        check("audio failure keeps submitted outcome", audio.WasSubmitted && audio.Code is not null);
        var audioStatus = await DialSubmission.ExecuteAsync(true, true, true, () => Task.FromResult(true), () => Task.FromResult(false), default);
        check("nonthrowing audio failure keeps submitted with warning", audioStatus.WasSubmitted && audioStatus.Code is not null);
    }
}
