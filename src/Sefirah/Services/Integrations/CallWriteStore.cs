using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sefirah.Services.Integrations;

/// <param name="RemoteCallId">CRM engagement id once known (created or found by reconciliation); later versions update it.</param>
/// <param name="LastCreateAttemptUtc">Written before every create request, so reconciliation knows a create may be in the remote search index lag window.</param>
public sealed record CallWriteRecord(string DurableKey, CallWriteConfirmation Confirmation, string? RemoteCallId, DateTimeOffset? LastCreateAttemptUtc);

/// <summary>The confirmation file exists but cannot be read (corrupt JSON, locked, no access). It is never overwritten.</summary>
public sealed class CallWriteStoreException(Exception inner)
    : Exception("Call write confirmations could not be read (" + inner.GetType().Name + ").", inner);

/// <summary>
/// Durable per-call confirmations and remote engagement ids, keyed by <see cref="Sefirah.Data.Models.CallEvent.DurableKey"/>.
/// JSON file, atomic replace on every change (same approach as <see cref="CallOutbox"/>). Holds phone numbers and notes,
/// so it lives in the app's LocalState; never tokens.
/// </summary>
public sealed class CallWriteStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string filePath;
    private readonly object sync = new();
    private Dictionary<string, CallWriteRecord>? records;

    public CallWriteStore(string filePath) => this.filePath = filePath;

    public CallWriteRecord? Get(string durableKey)
    {
        lock (sync)
            return Load().GetValueOrDefault(durableKey);
    }

    /// <summary>Stores a new confirmation. An existing record keeps its remote id and create timestamp.</summary>
    public CallWriteRecord SaveConfirmation(CallWriteConfirmation confirmation)
    {
        lock (sync)
        {
            var all = Load();
            var key = confirmation.Event.DurableKey;
            var record = all.TryGetValue(key, out var existing)
                ? existing with { Confirmation = confirmation }
                : new CallWriteRecord(key, confirmation, null, null);
            all[key] = record;
            Save(all);
            return record;
        }
    }

    /// <summary>
    /// Retention (F15): removes records not in <paramref name="keep"/> whose call started before <paramref name="cutoffUtc"/>.
    /// A record with a remote id stays as a tombstone without number, name or note, so the call is never created twice.
    /// </summary>
    public int PurgeBefore(DateTimeOffset cutoffUtc, IReadOnlySet<string> keep)
    {
        lock (sync)
        {
            var all = Load();
            var changed = 0;
            foreach (var record in all.Values.ToList())
            {
                var c = record.Confirmation;
                if (keep.Contains(record.DurableKey) || c.Event.StartUtc >= cutoffUtc || c.ConfirmedUtc >= cutoffUtc)
                    continue;
                if (record.RemoteCallId is null)
                    all.Remove(record.DurableKey);
                else if (c.Event.Number.Length > 0 || c.Target.DisplayName.Length > 0 || c.Note.Length > 0)
                    all[record.DurableKey] = record with
                    {
                        Confirmation = c with { Event = c.Event with { Number = string.Empty }, Target = c.Target with { DisplayName = string.Empty }, Note = string.Empty }
                    };
                else
                    continue;
                changed++;
            }
            if (changed > 0)
                Save(all);
            return changed;
        }
    }

    /// <summary>Drops a confirmation that was never sent (no remote id, no create attempt).</summary>
    public void RemoveUnsent(string durableKey)
    {
        lock (sync)
        {
            var all = Load();
            if (all.TryGetValue(durableKey, out var record) && record.RemoteCallId is null && record.LastCreateAttemptUtc is null)
            {
                all.Remove(durableKey);
                Save(all);
            }
        }
    }

    public void Update(CallWriteRecord record)
    {
        lock (sync)
        {
            var all = Load();
            all[record.DurableKey] = record;
            Save(all);
        }
    }

    private Dictionary<string, CallWriteRecord> Load()
    {
        if (records is not null)
            return records;
        var loaded = new Dictionary<string, CallWriteRecord>(StringComparer.Ordinal);
        if (File.Exists(filePath))
        {
            // A corrupt or locked file throws here: never overwrite confirmations we could not read. Retried on the next call.
            List<CallWriteRecord> list;
            try
            {
                list = JsonSerializer.Deserialize<List<CallWriteRecord>>(File.ReadAllText(filePath), JsonOptions) ?? [];
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                throw new CallWriteStoreException(ex);
            }
            foreach (var record in list)
                loaded[record.DurableKey] = record;
        }
        return records = loaded;
    }

    private void Save(Dictionary<string, CallWriteRecord> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var temp = filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all.Values.ToList(), JsonOptions));
        File.Move(temp, filePath, overwrite: true);
    }
}
