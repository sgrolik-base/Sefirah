using Sefirah.Services;
using Sefirah.Utils;

static class ActivationChecks
{
    public static void Run(Action<string, bool> check)
    {
        var pending = new PendingExternalActivation();
        var first = ExternalLinkParser.Parse("sms:123?body=one")!;
        var second = ExternalLinkParser.Parse("sms:456?body=two")!;
        pending.Replace(first, false);
        pending.Replace(second, false);
        check("two cold activations remain ordered", pending.Take()?.Link == first && pending.Take()?.Link == second);
        pending.Replace(ExternalLinkParser.Parse("tel:123"), false);
        pending.Replace(null, true);
        check("invalid cold link disarms queued call", pending.Take()?.IsRejection == true && pending.Take() is null);
        for (var i = 0; i < PendingExternalActivation.Capacity; i++) pending.Replace(first, false);
        check("queue reports overflow", !pending.Replace(second, false));
        check("modal failure rejects remaining activations explicitly", pending.RejectPending() == PendingExternalActivation.Capacity && pending.Take() is null);
        check("text needs explicit draft decision", ExternalDraftDecision.NeedsDecision("draft", 0));
        check("attachment needs explicit draft decision", ExternalDraftDecision.NeedsDecision("", 1));
        check("empty draft does not need decision", !ExternalDraftDecision.NeedsDecision("", 0));
        var ticket = new ExternalDraftTicket();
        ticket.Invalidate();
        check("changed draft invalidates confirmation", !ticket.Consume(true));
        var once = new ExternalDraftTicket();
        check("confirmation consumed once", once.Consume(true) && !once.Consume(true));
        var cancelled = new ExternalDraftTicket();
        check("cancel cannot be replayed as approval", !cancelled.Consume(false) && !cancelled.Consume(true));
        var text = "draft"; var attachments = new List<string> { "image" };
        ExternalDraftDecision.Apply(false, () => { text = "replacement"; attachments.Clear(); });
        check("cancel keeps text and attachment", text == "draft" && attachments.SequenceEqual(new[] { "image" }));
        ExternalDraftDecision.Apply(true, () => { text = "replacement"; attachments.Clear(); });
        check("replace executes once", text == "replacement" && attachments.Count == 0);
    }
}
