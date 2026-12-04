using Sefirah.Data.Models;

namespace Sefirah.Utils;

public enum DialRequestError { None, NotDialRequest, TooLarge, Malformed, DuplicateParameter, UnknownParameter, BadVersion, BadRequestId, UnknownSource, BadNumber, BadTimestamps, Expired, BadCrmIdentity, BadDisplayName, BadReturnUrl }

public sealed record DialRequestParseResult(DialRequestV1? Request, DialRequestError Error);

/// <summary>
/// Strict parser for DialRequest v1: <c>sefirah:dial?v=1&amp;id=..&amp;n=..&amp;src=..&amp;ts=..&amp;exp=..[&amp;portal=..&amp;type=..&amp;oid=..&amp;name=..&amp;ret=..]</c>.
/// Every field is an untrusted hint; nothing here proves which web page created the URI.
/// </summary>
public static class DialRequestParser
{
    public const int MaxUriLength = 2048;
    public const int MaxDisplayNameLength = 80;
    public const int MaxReturnUrlLength = 512;
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    private const string Prefix = "sefirah:dial?";
    private static readonly HashSet<string> Required = ["v", "id", "n", "src", "ts", "exp"];
    private static readonly HashSet<string> Optional = ["portal", "type", "oid", "name", "ret"];
    private static readonly string[] HubSpotHosts = ["app.hubspot.com", "app-eu1.hubspot.com"];
    private static readonly string[] CompassHosts = ["compass.basetools.cz"];
    private static readonly HashSet<string> HubSpotTypes = ["contact", "company", "deal", "0-1", "0-2", "0-3"];

    /// <summary>True for anything shaped like a dial request, so it can never fall through to scrcpy mirroring.</summary>
    public static bool IsDialRequestUri(string? rawUri)
    {
        if (rawUri is null || !rawUri.StartsWith("sefirah:", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = rawUri["sefirah:".Length..].TrimStart('/');
        if (!rest.StartsWith("dial", StringComparison.OrdinalIgnoreCase)) return false;
        return rest.Length == 4 || rest[4] is '?' or '/' or '#';
    }

    /// <summary>Stable activation key: a replayed request id maps to the same key in ExternalDialCoordinator.</summary>
    public static string ActivationId(DialRequestV1 request) => "dialrequest:" + request.RequestId;

    public static DialRequestParseResult Parse(string? rawUri, DateTimeOffset now)
    {
        if (!IsDialRequestUri(rawUri)) return Fail(DialRequestError.NotDialRequest);
        if (rawUri!.Length > MaxUriLength) return Fail(DialRequestError.TooLarge);
        if (!rawUri.StartsWith(Prefix, StringComparison.Ordinal) || rawUri.Contains('#')) return Fail(DialRequestError.Malformed);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in rawUri[Prefix.Length..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) return Fail(DialRequestError.Malformed);
            var key = pair[..eq];
            if (!Required.Contains(key) && !Optional.Contains(key)) return Fail(DialRequestError.UnknownParameter);
            if (!values.TryAdd(key, pair[(eq + 1)..])) return Fail(DialRequestError.DuplicateParameter);
        }

        if (values.GetValueOrDefault("v") != "1") return Fail(DialRequestError.BadVersion);

        var id = values.GetValueOrDefault("id") ?? string.Empty;
        if (id.Length is < 8 or > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return Fail(DialRequestError.BadRequestId);

        DialSource? source = values.GetValueOrDefault("src") switch
        {
            "hubspot" => DialSource.HubSpot,
            "compass" => DialSource.Compass,
            "tel" => DialSource.Tel,
            "other" => DialSource.Other,
            "apollo" => DialSource.Apollo,
            "lusha" => DialSource.Lusha,
            _ => null
        };
        if (source is null) return Fail(DialRequestError.UnknownSource);

        // Reuse the strict tel: validation (single percent-decoding, ASCII digits only, no USSD/extension/list).
        var rawNumber = values.GetValueOrDefault("n") ?? string.Empty;
        var link = rawNumber.Length == 0 ? null : ExternalLinkParser.Parse("tel:" + rawNumber);
        if (link is not { IsSms: false, Numbers.Count: 1 } || !PhoneNumberUtils.IsPhoneNumber(link.Numbers[0])) return Fail(DialRequestError.BadNumber);
        var number = link.Numbers[0];

        if (!TryUnixSeconds(values.GetValueOrDefault("ts"), out var created) || !TryUnixSeconds(values.GetValueOrDefault("exp"), out var expires)
            || expires <= created || expires - created > MaxLifetime || created > now + ClockSkew)
            return Fail(DialRequestError.BadTimestamps);
        if (expires <= now) return Fail(DialRequestError.Expired);

        if (!TryIdentity(source.Value, values, out var crm)) return Fail(DialRequestError.BadCrmIdentity);

        string? name = null;
        if (values.TryGetValue("name", out var rawName))
        {
            name = Decode(rawName)?.Trim();
            if (name is null || name.Length is 0 or > MaxDisplayNameLength || name.Any(IsUnsafeTextChar)) return Fail(DialRequestError.BadDisplayName);
        }

        Uri? returnUrl = null;
        if (values.TryGetValue("ret", out var rawReturn))
        {
            var decoded = Decode(rawReturn);
            if (decoded is null || decoded.Length > MaxReturnUrlLength || decoded.Any(c => c == '\\' || char.IsWhiteSpace(c) || char.IsControl(c))
                || !Uri.TryCreate(decoded, UriKind.Absolute, out returnUrl) || !IsAllowedReturnUrl(returnUrl, source.Value, crm))
                return Fail(DialRequestError.BadReturnUrl);
        }

        return new(new DialRequestV1(id, number, source.Value, created, expires, crm, name, returnUrl), DialRequestError.None);
    }

    /// <summary>
    /// Only https on the default port, no user info, no query or fragment, a host that belongs to the claimed source,
    /// and exactly the record page of the request's own CRM identity.
    /// </summary>
    public static bool IsAllowedReturnUrl(Uri? url, DialSource source, CrmIdentity? crm)
    {
        if (crm is null || url is not { IsAbsoluteUri: true } || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length > 0
            || url.Query.Length > 0 || url.Fragment.Length > 0) return false;
        var hosts = source switch { DialSource.HubSpot => HubSpotHosts, DialSource.Compass => CompassHosts, _ => [] };
        if (!hosts.Contains(url.IdnHost.ToLowerInvariant())) return false;
        var path = url.AbsolutePath.EndsWith('/') ? url.AbsolutePath[..^1] : url.AbsolutePath;
        return source switch
        {
            DialSource.HubSpot when crm.ObjectType.StartsWith("0-", StringComparison.Ordinal) => path == $"/contacts/{crm.PortalId}/record/{crm.ObjectType}/{crm.ObjectId}",
            DialSource.HubSpot => path == $"/contacts/{crm.PortalId}/{crm.ObjectType}/{crm.ObjectId}",
            DialSource.Compass => path == $"/clients/{crm.ObjectId}",
            _ => false
        };
    }

    private static bool TryIdentity(DialSource source, Dictionary<string, string> values, out CrmIdentity? crm)
    {
        crm = null;
        var portal = values.GetValueOrDefault("portal");
        var type = values.GetValueOrDefault("type");
        var objectId = values.GetValueOrDefault("oid");
        if (portal is null && type is null && objectId is null) return true;
        if (type is null || !IsDigits(objectId, 20)) return false;
        switch (source)
        {
            case DialSource.HubSpot when IsDigits(portal, 12) && HubSpotTypes.Contains(type):
            case DialSource.Compass when portal is null && type == "client":
                crm = new CrmIdentity(portal, type, objectId!);
                return true;
            default:
                return false;
        }
    }

    private static bool TryUnixSeconds(string? value, out DateTimeOffset time)
    {
        time = default;
        if (!IsDigits(value, 12) || !long.TryParse(value, out var seconds) || seconds > 253402300799) return false;
        time = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    private static bool IsDigits(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength && value.All(char.IsAsciiDigit);

    // Control characters and bidi overrides could disguise the shown name.
    private static bool IsUnsafeTextChar(char c) => char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '‎' or '‏';

    private static string? Decode(string value)
    {
        for (var i = 0; i < value.Length; i++)
            if (value[i] == '%')
            {
                if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])) return null;
                i += 2;
            }
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return null; }
    }

    private static DialRequestParseResult Fail(DialRequestError error) => new(null, error);
}
