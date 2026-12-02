using Sefirah.Services;
using Sefirah.Utils;

static class ActivationChecks
{
    public static void Run(Action<string, bool> check)
    {
        var pending = new PendingExternalActivation();
        var valid = ExternalLinkParser.Parse("tel:123")!;
        pending.Replace(valid, false);
        pending.Replace(null, true);
        var invalid = pending.Take();
        check("valid then invalid replaces and consumes", invalid is { IsRejection: true, Link: null } && pending.Take() is null);
        pending.Replace(null, true);
        pending.Replace(valid, false);
        var request = pending.Take();
        check("invalid then valid replaces and consumes", request is { IsRejection: false, Link: not null } && pending.Take() is null);
        var calls = 0;
        var dial = new ExternalDialCoordinator(new ManualClock(), (_, _, _, _) => { calls++; return Task.FromResult(new Sefirah.Data.Models.DialResult(Sefirah.Data.Models.DialOutcome.Submitted, "submitted")); });
        dial.Request(request!.Id, "123", "A", "T", true, true);
        dial.Request(request.Id, "123", "A", "T", true, true);
        pending.Replace(valid, false);
        var next = pending.Take()!;
        dial.Request(next.Id, "123", "A", "T", true, true);
        check("same handoff identity dedupes and independent activation redials", next.Id != request.Id && calls == 2);
    }
}
