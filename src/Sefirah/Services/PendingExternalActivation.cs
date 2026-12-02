using Sefirah.Utils;

namespace Sefirah.Services;

public sealed partial record ExternalActivation(string Id, ExternalLink? Link, bool IsRejection)
{
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class PendingExternalActivation
{
    public const int Capacity = 8;
    public int RejectPending()
    {
        var count = pending.Count;
        pending.Clear();
        return count;
    }
    private readonly Queue<ExternalActivation> pending = new();

    public bool Replace(ExternalLink? value, bool isRejection)
    {
        if (value is null && !isRejection) return false;
        if (isRejection)
        {
            // An invalid link disarms any queued call before the UI can dispatch it.
            var retained = pending.Where(a => a.Link?.IsSms == true).ToArray();
            pending.Clear();
            foreach (var activation in retained) pending.Enqueue(activation);
        }
        if (pending.Count >= Capacity) return false;
        pending.Enqueue(new(Guid.NewGuid().ToString(), value, isRejection));
        return true;
    }

    public bool HasPending => pending.Count > 0;

    public ExternalActivation? Take() => pending.Count == 0 ? null : pending.Dequeue();
}

public static class ExternalDraftDecision
{
    public static bool NeedsDecision(string? text, int attachmentCount) => !string.IsNullOrEmpty(text) || attachmentCount > 0;
    public static void Apply(bool replace, Action applyReplacement)
    {
        if (replace) applyReplacement();
    }
}

public sealed class ExternalDraftTicket
{
    private bool invalidated;
    private bool consumed;
    public void Invalidate() => invalidated = true;
    public bool Consume(bool approved)
    {
        if (consumed) return false;
        consumed = true;
        return approved && !invalidated;
    }
}
