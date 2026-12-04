using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Sefirah.Services.Integrations.Compass;

/// <summary>Production <see cref="ICompassHttp"/> for compass.basetools.cz. No automatic retries; tokens and bodies are never logged.</summary>
public sealed class HttpClientCompassHttp : ICompassHttp
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<CompassHttpResponse> SendAsync(CompassHttpRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
        if (request.BearerToken is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.BearerToken);
        if (request.Headers is not null)
            foreach (var (name, value) in request.Headers)
                message.Headers.TryAddWithoutValidation(name, value);
        if (request.Form is not null)
            message.Content = new FormUrlEncodedContent(request.Form);
        else if (request.JsonBody is not null)
            message.Content = new StringContent(request.JsonBody, Encoding.UTF8, "application/json");

        try
        {
            using var response = await Client.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var retryAfter = response.Headers.RetryAfter switch
            {
                { Delta: { } delta } => delta,
                { Date: { } date } => date - DateTimeOffset.UtcNow,
                _ => (TimeSpan?)null
            };
            var sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : null;
            return new CompassHttpResponse((int)response.StatusCode, body, response.Content.Headers.ContentType?.MediaType, retryAfter, sessionId);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Compass request timed out.");
        }
    }
}
