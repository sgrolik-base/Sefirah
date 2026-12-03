using System.Net.Http;
using System.Text;
using Sefirah.Utils;

namespace Sefirah.Services;

/// <summary>
/// Sends call events to the local Call Cockpit server (fire-and-forget, 1.5 s timeout) and appends
/// them to Documents\Sefirah\call-events.jsonl. Never throws and never blocks the caller.
/// </summary>
public sealed class CallEventPublisher(IGeneralSettingsService settings, ILogger logger)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1.5) };
    private static readonly SemaphoreSlim FileGate = new(1, 1);

    public static string EventsFile { get; } = Path.Combine(CallLogExporter.ExportFolder, "call-events.jsonl");

    private readonly CallEventTracker tracker = new();

    public bool IsEnabled => settings.SendCallEvents;

    public bool WasSent(string callId, string type) => tracker.WasSent(callId, type);

    public string CallIdForKey(string key, string type) => tracker.CallIdForKey(key, type);

    public void Publish(string callId, string type, string? rawNumber, string? displayName)
    {
        try
        {
            if (!IsEnabled || string.IsNullOrEmpty(callId))
                return;

            var callEvent = tracker.Observe(callId, type, rawNumber, displayName, DateTimeOffset.Now);
            if (callEvent is null)
                return;

            var json = CallEventPayload.ToJson(callEvent);
            var url = settings.CallCockpitUrl;
            _ = Task.Run(() => SendAsync(json, url));
        }
        catch (Exception ex)
        {
            logger.Debug($"Failed to publish call event {type} for {callId}.", ex);
        }
    }

    private async Task SendAsync(string json, string url)
    {
        try
        {
            await FileGate.WaitAsync().ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(CallLogExporter.ExportFolder);
                await File.AppendAllTextAsync(EventsFile, json + "\n").ConfigureAwait(false);
            }
            finally
            {
                FileGate.Release();
            }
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
