using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>
/// One-shot loopback receiver for the OAuth redirect (RFC 8252). Listens on 127.0.0.1 only, on a random free port,
/// only while a sign-in started by the user is waiting. Uses a raw socket so no URL ACL/admin rights are needed.
/// </summary>
public sealed class LoopbackAuthorizationReceiver : IAuthorizationCodeReceiver
{
    private TcpListener? listener;

    public string RedirectUri
    {
        get
        {
            listener ??= StartListener();
            return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        }
    }

    private static TcpListener StartListener()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return l;
    }

    public async Task<AuthorizationCallback> WaitForCallbackAsync(Uri authorizationUrl, CancellationToken cancellationToken)
    {
        var active = listener ??= StartListener();
        try
        {
            while (true)
            {
                using var client = await active.AcceptTcpClientAsync(cancellationToken);
                using var stream = client.GetStream();
                var requestLine = await ReadRequestLineAsync(stream, cancellationToken);
                var target = requestLine?.Split(' ') is [ "GET", var path, ..] ? path : null;
                var query = target is not null && target.StartsWith("/?") ? ParseQuery(target[2..]) : null;
                if (query is null || (!query.ContainsKey("code") && !query.ContainsKey("error")))
                {
                    await WriteAsync(stream, "404 Not Found", "", cancellationToken);
                    continue;
                }
                await WriteAsync(stream, "200 OK", "<!doctype html><meta charset=\"utf-8\"><p>Přihlášení dokončeno. Toto okno můžete zavřít a vrátit se do Sefirah.</p>", cancellationToken);
                return new AuthorizationCallback(query.GetValueOrDefault("code"), query.GetValueOrDefault("state"), query.GetValueOrDefault("error"), query.GetValueOrDefault("iss"));
            }
        }
        finally
        {
            active.Stop();
            listener = null;
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (n == 0) break;
            read += n;
            var text = Encoding.ASCII.GetString(buffer, 0, read);
            var end = text.IndexOf("\r\n", StringComparison.Ordinal);
            if (end >= 0) return text[..end];
        }
        return null;
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0]))
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First().Length > 1 ? g.First()[1].Replace('+', ' ') : ""));

    private static async Task WriteAsync(NetworkStream stream, string status, string html, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}
