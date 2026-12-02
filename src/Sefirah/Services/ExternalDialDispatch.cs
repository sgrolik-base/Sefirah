using Sefirah.Data.Models;
using Sefirah.Utils;

namespace Sefirah.Services;

public enum ExternalDialDispatchKind { Drop, Disabled, AlreadyProcessed, Dispatch }

public sealed record ExternalDialDispatchDecision(ExternalDialDispatchKind Kind, string? RequestId = null, DateTimeOffset? ExpiresAt = null);

/// <summary>Decides what happens to a queued tel:/sefirah:dial call activation. Pure, so the guarantees are testable.</summary>
public static class ExternalDialDispatch
{
    public static readonly TimeSpan MaxQueueAge = TimeSpan.FromSeconds(60);

    /// <param name="blocked">A dialog was shown, a call was already dispatched in this pass, or a call is active.</param>
    public static ExternalDialDispatchDecision Decide(ExternalActivation activation, DateTimeOffset now, bool blocked, bool acceptCrmDialRequests, DialRequestReplayGuard replay)
    {
        var request = activation.Link?.DialRequest;
        if (blocked || now - activation.ReceivedAt >= MaxQueueAge || request?.ExpiresAtUtc <= now) return new(ExternalDialDispatchKind.Drop);
        if (request is null) return new(ExternalDialDispatchKind.Dispatch, activation.Id);
        // Disabled by default until the user turns it on in Settings → General.
        if (!acceptCrmDialRequests) return new(ExternalDialDispatchKind.Disabled);
        // Persisted, so a replayed URI cannot dial again even after an app restart.
        if (!replay.TryAccept(request, now)) return new(ExternalDialDispatchKind.AlreadyProcessed);
        return new(ExternalDialDispatchKind.Dispatch, DialRequestParser.ActivationId(request), request.ExpiresAtUtc);
    }
}

/// <summary>
/// Remembers accepted DialRequest ids until they expire (at most 5 minutes), stored as "id:expUnix|..." text
/// so the check survives a restart. Ids are [A-Za-z0-9_-] only, so the separators cannot collide.
/// </summary>
public sealed class DialRequestReplayGuard(Func<string?> load, Action<string> save)
{
    public const int Capacity = 256;
    private readonly object gate = new();

    public bool HasSeen(string requestId, DateTimeOffset now)
    {
        lock (gate) return Load(now).Any(e => e.Id == requestId);
    }

    /// <summary>Records the id and returns true, or returns false when the id was already accepted.</summary>
    public bool TryAccept(DialRequestV1 request, DateTimeOffset now)
    {
        lock (gate)
        {
            var entries = Load(now);
            if (entries.Any(e => e.Id == request.RequestId)) return false;
            entries.Add((request.RequestId, request.ExpiresAtUtc.ToUnixTimeSeconds()));
            if (entries.Count > Capacity) entries.RemoveRange(0, entries.Count - Capacity);
            save(string.Join('|', entries.Select(e => $"{e.Id}:{e.Expires}")));
            return true;
        }
    }

    private List<(string Id, long Expires)> Load(DateTimeOffset now)
    {
        var list = new List<(string, long)>();
        var nowSeconds = now.ToUnixTimeSeconds();
        foreach (var item in (load() ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split(':');
            if (parts.Length == 2 && parts[0].Length > 0 && long.TryParse(parts[1], out var expires) && expires > nowSeconds)
                list.Add((parts[0], expires));
        }
        return list;
    }
}
