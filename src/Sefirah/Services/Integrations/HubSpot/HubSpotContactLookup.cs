using System.Net.Http;
using System.Text.Json;

namespace Sefirah.Services.Integrations.HubSpot;

/// <summary>Thrown when HubSpot answers a read with a non-success status (status code only; the body may contain personal data).</summary>
public sealed class HubSpotRequestException(int statusCode) : Exception($"HubSpot request failed with status {statusCode}.")
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Read-only contact search by phone number for the post-call draft. Returns every match: when several contacts share the number
/// the draft makes the user pick one. Does nothing until HubSpot is configured.
/// Matching uses EQ on <c>phone</c>/<c>mobilephone</c>; HubSpot stores numbers as typed, so other formats may not match (to verify in a sandbox portal).
/// </summary>
public sealed class HubSpotContactLookup(IHubSpotHttp http, IHubSpotCredentialStore credentials)
{
    public async Task<IReadOnlyList<CrmTarget>> FindByPhoneAsync(string number, CancellationToken cancellationToken)
    {
        var credential = credentials.Get();
        if (credential is null || string.IsNullOrWhiteSpace(number))
            return [];

        var body = JsonSerializer.Serialize(new
        {
            filterGroups = new[] { "phone", "mobilephone" }
                .Select(property => new { filters = new[] { new { propertyName = property, @operator = "EQ", value = number } } })
                .ToArray(),
            properties = new[] { "firstname", "lastname", "company" },
            limit = 20
        });
        var response = await http.SendAsync(HttpMethod.Post, "/crm/v3/objects/contacts/search", body, credential.AccessToken, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is < 200 or >= 300)
            throw new HubSpotRequestException(response.StatusCode);

        var targets = new List<CrmTarget>();
        using var doc = JsonDocument.Parse(response.Body);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return targets;
        foreach (var result in results.EnumerateArray())
        {
            if (!result.TryGetProperty("id", out var idElement) || idElement.GetString() is not { Length: > 0 } id || targets.Any(t => t.ObjectId == id))
                continue;
            result.TryGetProperty("properties", out var props);
            var name = $"{Read(props, "firstname")} {Read(props, "lastname")}".Trim();
            var company = Read(props, "company");
            var display = (name, company) switch
            {
                ({ Length: > 0 }, { Length: > 0 }) => $"{name} ({company})",
                ({ Length: > 0 }, _) => name,
                (_, { Length: > 0 }) => company,
                _ => "Kontakt " + id
            };
            targets.Add(new CrmTarget(credential.PortalId, CrmObjectType.Contact, id, display));
        }
        return targets;
    }

    /// <summary>
    /// Read-only check of a record named by an (unauthenticated) dial link: GET /crm/v3/objects/{type}/{id} in the configured portal.
    /// Returns null when HubSpot is not configured, the portal differs (no request is sent) or the record does not exist (404).
    /// The display name comes from HubSpot, never from the link.
    /// </summary>
    public async Task<CrmTarget?> GetRecordAsync(string portalId, CrmObjectType type, string objectId, CancellationToken cancellationToken)
    {
        var credential = credentials.Get();
        if (credential is null || string.IsNullOrWhiteSpace(objectId) || !objectId.All(char.IsAsciiDigit) || portalId != credential.PortalId)
            return null;

        var (collection, properties, label) = type switch
        {
            CrmObjectType.Contact => ("contacts", "firstname,lastname,company", "Kontakt"),
            CrmObjectType.Company => ("companies", "name", "Firma"),
            _ => ("deals", "dealname", "Obchod")
        };
        var response = await http.SendAsync(HttpMethod.Get, $"/crm/v3/objects/{collection}/{objectId}?properties={properties}", null, credential.AccessToken, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == 404)
            return null;
        if (response.StatusCode is < 200 or >= 300)
            throw new HubSpotRequestException(response.StatusCode);

        using var doc = JsonDocument.Parse(response.Body);
        if (!doc.RootElement.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String || idElement.GetString() != objectId)
            return null;
        doc.RootElement.TryGetProperty("properties", out var props);
        var name = type switch
        {
            CrmObjectType.Contact => ContactDisplay(props),
            CrmObjectType.Company => Read(props, "name"),
            _ => Read(props, "dealname")
        };
        return new CrmTarget(credential.PortalId, type, objectId, name.Length > 0 ? name : $"{label} {objectId}");
    }

    private static string ContactDisplay(JsonElement props)
    {
        var name = $"{Read(props, "firstname")} {Read(props, "lastname")}".Trim();
        var company = Read(props, "company");
        return (name, company) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{name} ({company})",
            ({ Length: > 0 }, _) => name,
            _ => company
        };
    }

    private static string Read(JsonElement props, string name) =>
        props.ValueKind == JsonValueKind.Object && props.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : string.Empty;
}
