using System.Net.Http.Headers;
using System.Text;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>Production <see cref="IGoogleHttp"/>. No automatic retries; request/response bodies are never logged.</summary>
public sealed class HttpClientGoogleHttp : IGoogleHttp
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

    public async Task<GoogleHttpResponse> SendAsync(GoogleHttpRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
        if (request.BearerToken is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", request.BearerToken);
        if (request.Form is not null)
            message.Content = new FormUrlEncodedContent(request.Form);
        else if (request.JsonBody is not null)
            message.Content = new StringContent(request.JsonBody, Encoding.UTF8, "application/json");

        try
        {
            using var response = await Client.SendAsync(message, cancellationToken);
            return new GoogleHttpResponse((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Google request timed out.");
        }
    }
}
