using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sefirah.Services.Integrations.Compass;

public enum CompassCallStatus { Ok, ToolError, Unauthorized, RateLimited, ServerError }

/// <param name="Result">Structured tool result (<c>structuredContent</c>, or the first text block parsed as JSON); null when absent.</param>
/// <param name="Message">Tool error text for the UI (may contain client data: show it, never log it).</param>
public sealed record CompassToolResult(CompassCallStatus Status, JsonNode? Result = null, string? Message = null, TimeSpan? RetryAfter = null);

/// <summary>
/// Minimal MCP client (Streamable HTTP, JSON-RPC 2.0) for <see cref="CompassOAuthClient.Resource"/>: <c>initialize</c>, then
/// <c>tools/call</c>. A 401 is answered once with a forced token refresh and a repeat of the same request (a 401 is refused before
/// the tool runs, and writes carry an idempotency key anyway). Timeouts and transport failures propagate to the caller.
/// </summary>
public sealed class CompassMcpClient(ICompassHttp http, CompassOAuthClient auth)
{
    public const string ProtocolVersion = "2025-06-18";
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? sessionId;
    private bool initialized;
    private bool versionAccepted;
    private int nextId = 1;

    /// <summary>Calls one tool. Throws <see cref="CompassReconnectRequiredException"/> when no valid sign-in exists.</summary>
    public async Task<CompassToolResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var token = await auth.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            var refreshed = false;
            var reinitialized = false;
            while (true)
            {
                if (!initialized)
                {
                    var init = await InitializeAsync(token, cancellationToken).ConfigureAwait(false);
                    if (init.StatusCode == 401 && !refreshed)
                    {
                        token = await auth.GetAccessTokenAsync(cancellationToken, forceRefresh: true).ConfigureAwait(false);
                        refreshed = true;
                        continue;
                    }
                    if (Failure(init) is { } initFailure)
                        return initFailure;
                }

                var id = nextId++;
                var request = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments.DeepClone() }
                };
                var response = await PostAsync(request.ToJsonString(), token, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == 401 && !refreshed)
                {
                    token = await auth.GetAccessTokenAsync(cancellationToken, forceRefresh: true).ConfigureAwait(false);
                    refreshed = true;
                    initialized = false;
                    sessionId = null;
                    continue;
                }
                if (response.StatusCode == 404 && sessionId is not null && !reinitialized)
                {
                    // Session ended on the server (Streamable HTTP): start a new one and repeat once.
                    reinitialized = true;
                    initialized = false;
                    sessionId = null;
                    continue;
                }
                return Failure(response) ?? ReadToolResult(response, id);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<CompassHttpResponse> InitializeAsync(string token, CancellationToken cancellationToken)
    {
        sessionId = null;
        versionAccepted = false;
        var init = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = nextId++,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = CompassOAuthClient.ClientName, ["version"] = "1" }
            }
        };
        var response = await PostAsync(init.ToJsonString(), token, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is < 200 or >= 300)
            return response;
        sessionId = response.SessionId;
        versionAccepted = true; // MCP: the header goes on every request after initialize, including notifications/initialized
        var notified = await PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", token, cancellationToken).ConfigureAwait(false);
        if (notified.StatusCode is < 200 or >= 300)
            return notified;
        initialized = true;
        return response;
    }

    private Task<CompassHttpResponse> PostAsync(string body, string token, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { ["Accept"] = "application/json, text/event-stream" };
        if (sessionId is not null)
            headers["Mcp-Session-Id"] = sessionId;
        if (versionAccepted)
            headers["MCP-Protocol-Version"] = ProtocolVersion;
        return http.SendAsync(new CompassHttpRequest("POST", CompassOAuthClient.Resource, token, body, Headers: headers), cancellationToken);
    }

    private static CompassToolResult? Failure(CompassHttpResponse response) => response.StatusCode switch
    {
        >= 200 and < 300 => null,
        401 => new CompassToolResult(CompassCallStatus.Unauthorized),
        429 => new CompassToolResult(CompassCallStatus.RateLimited, RetryAfter: response.RetryAfter),
        >= 500 => new CompassToolResult(CompassCallStatus.ServerError),
        _ => new CompassToolResult(CompassCallStatus.ToolError, Message: $"HTTP {response.StatusCode}") // 400, 403 insufficient scope, 404
    };

    /// <summary>Reads the JSON-RPC response with <paramref name="id"/> from a JSON body or a <c>text/event-stream</c> body.</summary>
    internal static CompassToolResult ReadToolResult(CompassHttpResponse response, int id)
    {
        var message = FindMessage(response, id);
        if (message is null)
            return new CompassToolResult(CompassCallStatus.ServerError, Message: "Neplatná odpověď serveru.");
        if (message["error"] is JsonObject error)
        {
            var errorMessage = error["message"] is JsonValue m && m.TryGetValue<string>(out var em) ? em : null;
            // Only codes that mean "the request was never executed" are a definite refusal. -32603 Internal error and any server-defined
            // code may come after the write was committed: ServerError, so the sink reports Unknown and replays with the SAME key.
            var code = error["code"] is JsonValue c && c.TryGetValue<int>(out var ec) ? ec : (int?)null;
            return new CompassToolResult(code is -32700 or -32600 or -32601 or -32602 ? CompassCallStatus.ToolError : CompassCallStatus.ServerError, Message: errorMessage);
        }
        if (message["result"] is not JsonObject result)
            return new CompassToolResult(CompassCallStatus.ServerError, Message: "Neplatná odpověď serveru.");

        string? text = null;
        if (result["content"] is JsonArray content)
            text = content.OfType<JsonObject>().Where(c => (string?)c["type"] == "text").Select(c => (string?)c["text"]).FirstOrDefault(t => t is not null);
        if (result["isError"] is JsonValue isError && isError.TryGetValue<bool>(out var failed) && failed)
            return new CompassToolResult(CompassCallStatus.ToolError, Message: text);
        var structured = result["structuredContent"]?.DeepClone() ?? TryParse(text);
        return new CompassToolResult(CompassCallStatus.Ok, structured, text);
    }

    private static JsonObject? FindMessage(CompassHttpResponse response, int id)
    {
        IEnumerable<string> payloads = response.ContentType?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true
            ? SseData(response.Body)
            : [response.Body];
        foreach (var payload in payloads)
        {
            if (TryParse(payload) is JsonObject message && message["id"] is JsonValue v && v.TryGetValue<int>(out var messageId) && messageId == id)
                return message;
        }
        return null;
    }

    private static IEnumerable<string> SseData(string body)
    {
        var data = new List<string>();
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0)
            {
                if (data.Count > 0) yield return string.Join('\n', data);
                data.Clear();
            }
            else if (raw.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Add(raw[5..].TrimStart(' '));
            }
        }
        if (data.Count > 0) yield return string.Join('\n', data);
    }

    private static JsonNode? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
