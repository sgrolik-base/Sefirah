using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Sefirah.Services.Integrations.HubSpot;

/// <summary>Production <see cref="IHubSpotHttp"/> over https://api.hubapi.com. Logs nothing (token and bodies stay out of logs).</summary>
public sealed class HttpClientHubSpotHttp : IHubSpotHttp
{
    private static readonly Uri BaseAddress = new("https://api.hubapi.com");
    private readonly HttpClient client = new() { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(30) };

    public async Task<HubSpotHttpResponse> SendAsync(HttpMethod method, string path, string? jsonBody, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => (TimeSpan?)null
        };
        return new HubSpotHttpResponse((int)response.StatusCode, body, retryAfter);
    }
}
