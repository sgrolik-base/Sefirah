using System.Threading.Channels;

namespace Sefirah.Services;

/// <summary>
/// Runs queued work one item at a time, strictly in the order it was enqueued, on a single background reader.
/// A failing item is reported to <paramref name="onError"/> and does not stop the queue.
/// </summary>
public sealed class CallEventQueue
{
    private readonly Channel<Func<Task>> channel =
        Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<Exception> onError;

    public CallEventQueue(Action<Exception> onError)
    {
        this.onError = onError;
        Completion = Task.Run(ReadAsync);
    }

    /// <summary>Finishes after <see cref="Complete"/> once every queued item has run.</summary>
    public Task Completion { get; }

    public bool Enqueue(Func<Task> work) => channel.Writer.TryWrite(work);

    public void Complete() => channel.Writer.TryComplete();

    private async Task ReadAsync()
    {
        await foreach (var work in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        }
    }
}

/// <summary>Appends lines to the call-events jsonl, keeping one previous file once it grows too large.</summary>
public static class CallEventLogFile
{
    public const long MaxBytes = 5 * 1024 * 1024;

    public static string RotatedPath(string path) =>
        Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, Path.GetFileNameWithoutExtension(path) + ".1" + Path.GetExtension(path));

    public static bool NeedsRotation(long currentLength, long maxBytes) => currentLength > maxBytes;

    /// <summary>When the file exceeds <paramref name="maxBytes"/>, renames it to name.1.ext (replacing an older one) before appending.</summary>
    public static async Task AppendLineAsync(string path, string line, long maxBytes = MaxBytes)
    {
        var file = new FileInfo(path);
        if (file.Exists && NeedsRotation(file.Length, maxBytes))
            File.Move(path, RotatedPath(path), overwrite: true);

        await File.AppendAllTextAsync(path, line + "\n").ConfigureAwait(false);
    }
}
