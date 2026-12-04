using Sefirah.Data.Enums;
using Sefirah.Services;

namespace Sefirah.Utils;

/// <summary>What the Sales tab does with a navigation or new-window request from the embedded Call Cockpit.</summary>
public enum CockpitLinkAction
{
    /// <summary>Same origin as the cockpit page: stays in the WebView.</summary>
    Allow,
    /// <summary>tel: / sms: / smsto:: handled by Sefirah's own dialer or SMS draft.</summary>
    Telephony,
    /// <summary>Other http(s) page: opened in the default browser.</summary>
    Browser,
    /// <summary>Anything else: cancelled.</summary>
    Block
}

/// <summary>
/// Pure helpers for the Sales tab (no I/O, unit-tested in tests/Sefirah.LogicChecks).
/// </summary>
public static class SalesCockpit
{
    public const string PagePath = "/cockpit";

    public const string StartScript = @"C:\Users\s.grolik\Desktop\Work Folder\Klientska_DB\START_COCKPIT.bat";

    /// <summary>Origin of the Call Cockpit URL setting + "/cockpit"; null when the setting is not an allowed loopback address.</summary>
    public static Uri? PageUri(string? callCockpitUrl)
    {
        if (!CallEventPayload.IsAllowedUrl(callCockpitUrl))
            return null;
        var uri = new Uri(callCockpitUrl!);
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + PagePath);
    }

    /// <summary>Cockpit page in Sefirah's look: transparent background, app theme and accent colour (RRGGBB) as query parameters.</summary>
    public static Uri EmbedUri(Uri page, bool dark, byte r, byte g, byte b) =>
        new(page.GetLeftPart(UriPartial.Path) + $"?host=sefirah&theme={(dark ? "dark" : "light")}&accent={r:X2}{g:X2}{b:X2}");

    /// <summary>Decides where a link goes. A new window never opens inside Sefirah, so same-origin pages go to the browser then.</summary>
    public static CockpitLinkAction Classify(string? target, Uri page, bool newWindow = false)
    {
        if (string.IsNullOrWhiteSpace(target))
            return CockpitLinkAction.Block;

        var colon = target.IndexOf(':');
        var scheme = colon > 0 ? target[..colon].Trim() : string.Empty;
        if (scheme.Equals("tel", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("sms", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("smsto", StringComparison.OrdinalIgnoreCase))
            return CockpitLinkAction.Telephony;

        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return CockpitLinkAction.Block;

        return IsSameOrigin(uri, page) && !newWindow ? CockpitLinkAction.Allow : CockpitLinkAction.Browser;
    }

    private static bool IsSameOrigin(Uri uri, Uri page) =>
        uri.Scheme == page.Scheme
        && string.Equals(uri.Host, page.Host, StringComparison.OrdinalIgnoreCase)
        && uri.Port == page.Port
        && string.IsNullOrEmpty(uri.UserInfo);
}

/// <summary>
/// Lets the Sales tab take focus once per call when it starts ringing (incoming) or dialing (outgoing). Thread-safe.
/// A key may switch again after <see cref="RepeatAfter"/>: phone-app calls are keyed by number, and a declined
/// call may never send the message that would clear its key.
/// </summary>
public sealed class SalesAutoSwitchGate
{
    private const int MaxCalls = 64;
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, DateTime> seen = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    private readonly Lock gate = new();

    public static bool IsCallStart(CallingPhoneCallStatus status) =>
        status is CallingPhoneCallStatus.Incoming or CallingPhoneCallStatus.Dialing;

    public bool ShouldSwitch(bool enabled, string? callKey, CallingPhoneCallStatus status, DateTime? now = null)
    {
        if (!enabled || string.IsNullOrEmpty(callKey) || !IsCallStart(status))
            return false;

        var time = now ?? DateTime.UtcNow;
        lock (gate)
        {
            if (seen.TryGetValue(callKey, out var last))
            {
                if (time - last < RepeatAfter)
                    return false;
            }
            else
            {
                order.Enqueue(callKey);
            }
            seen[callKey] = time;
            while (order.Count > MaxCalls)
                seen.Remove(order.Dequeue());
            return true;
        }
    }

    /// <summary>Lets a reused key (phone-app calls are keyed by number) switch again on the next call.</summary>
    public void Forget(string callKey)
    {
        lock (gate)
        {
            // Keep the key in the trim queue (no duplicate entries); just mark it as expired.
            if (seen.ContainsKey(callKey))
                seen[callKey] = DateTime.MinValue;
        }
    }
}
