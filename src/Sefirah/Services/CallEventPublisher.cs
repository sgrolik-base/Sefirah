using System.Net.Http;
using System.Text;
using Sefirah.Utils;

namespace Sefirah.Services;

/// <summary>
/// Sends call events to the local Call Cockpit server (1.5 s timeout) and appends them to
/// Documents\Sefirah\call-events.jsonl. Events are delivered one at a time in the order they were
/// published, on a background queue. Never throws and never blocks the caller.
/// </summary>
public sealed class CallEventPublisher
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(1.5)
    };

    public static string EventsFile { get; } = Path.Combine(CallLogExporter.ExportFolder, "call-events.jsonl");

    private readonly IGeneralSettingsService settings;
    private readonly ILogger logger;
    private readonly CallEventTracker tracker = new();
    private readonly CallEventQueue queue;

    public CallEventPublisher(IGeneralSettingsService settings, ILogger logger)
    {
        this.settings = settings;
        this.logger = logger;
        queue = new CallEventQueue(ex => logger.Debug("Failed to deliver call event.", ex));
    }

    public bool IsEnabled => settings.SendCallEvents;

    public bool WasSent(string callId, string type) => tracker.WasSent(callId, type);

    public string CallIdForKey(string key, string type) => tracker.CallIdForKey(key, type, DateTimeOffset.Now);

    public void Publish(string callId, string type, string? direction, string? rawNumber, string? displayName) =>
        Publish(callId, type, direction, () => Task.FromResult<(string?, string?)>((rawNumber, displayName)));

    /// <summary>
    /// Queues the event in call order; <paramref name="details"/> (number, contact name) is resolved on the queue,
    /// so a slow lookup never lets a later event overtake an earlier one.
    /// </summary>
    public void Publish(string callId, string type, string? direction, Func<Task<(string? Number, string? Name)>> details)
    {
        try
        {
            if (!IsEnabled || string.IsNullOrEmpty(callId))
                return;

            var now = DateTimeOffset.Now;
            var url = settings.CallCockpitUrl;
            queue.Enqueue(() => DeliverAsync(callId, type, direction, details, now, url));
        }
        catch (Exception ex)
        {
            logger.Debug($"Failed to publish call event {type} for {callId}.", ex);
        }
    }

    private async Task DeliverAsync(string callId, string type, string? direction,
        Func<Task<(string? Number, string? Name)>> details, DateTimeOffset now, string url)
    {
        if (tracker.WasSent(callId, type))
            return;

        string? number = null, name = null;
        try
        {
            (number, name) = await details().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Debug($"Failed to read call details for {callId}.", ex);
        }

        var callEvent = tracker.Observe(callId, type, number, name, now, direction);
        if (callEvent is null)
            return;

        var json = CallEventPayload.ToJson(callEvent);
        try
        {
            Directory.CreateDirectory(CallLogExporter.ExportFolder);
            await CallEventLogFile.AppendLineAsync(EventsFile, json).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Debug("Failed to append call event to call-events.jsonl.", ex);
        }

        if (!CallEventPayload.IsAllowedUrl(url))
        {
            logger.Debug("Call Cockpit URL is not a http://127.0.0.1 or http://localhost address; event not sent.");
            return;
        }

        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(url, content).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Debug("Call Cockpit did not accept the call event.", ex);
        }
    }
}
