using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sefirah.Services.Integrations.Compass;

/// <param name="Revision">Confirmation revision, part of the idempotency key; increases only when a rejected write is confirmed again.</param>
/// <param name="RemoteEntryId">Compass <c>zapis_id</c> once written.</param>
/// <param name="FirstSendAttemptUtc">Written before the first request with this revision's key; Compass keeps a key for 24 h.</param>
/// <param name="RejectReason">Compass's refusal text, shown in the UI only (may contain client data; never logged).</param>
public sealed record CompassWriteRecord(string DurableKey, CompassCallConfirmation Confirmation, int Revision, string? RemoteEntryId, DateTimeOffset? FirstSendAttemptUtc, string? RejectReason = null);

/// <summary>
/// Durable per-call Compass confirmations, keyed by the call's durable key (separate from the HubSpot <see cref="CallWriteStore"/>:
/// one call may be written to both). JSON file, atomic replace on every change; a file that cannot be read throws
/// <see cref="CallWriteStoreException"/> and is never overwritten. Holds numbers and notes, never tokens.
/// </summary>
public sealed class CompassWriteStore(string filePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly object sync = new();
    private Dictionary<string, CompassWriteRecord>? records;

    public CompassWriteRecord? Get(string durableKey)
    {
        lock (sync)
            return Load().GetValueOrDefault(durableKey);
    }

    /// <summary>Stores a confirmation. Replacing an existing one starts a new revision (new idempotency key, no send attempt yet).</summary>
    public CompassWriteRecord SaveConfirmation(CompassCallConfirmation confirmation)
    {
        lock (sync)
        {
            var all = Load();
            var key = confirmation.Event.DurableKey;
            var record = all.TryGetValue(key, out var existing)
                ? existing with { Confirmation = confirmation, Revision = existing.Revision + 1, FirstSendAttemptUtc = null, RejectReason = null }
                : new CompassWriteRecord(key, confirmation, 1, null, null);
            all[key] = record;
            Save(all);
            return record;
        }
    }

    public void Update(CompassWriteRecord record)
    {
        lock (sync)
        {
            var all = Load();
            all[record.DurableKey] = record;
            Save(all);
        }
    }

    /// <summary>Drops a confirmation that was never sent.</summary>
    public void RemoveUnsent(string durableKey)
    {
        lock (sync)
        {
            var all = Load();
            if (all.TryGetValue(durableKey, out var record) && record.RemoteEntryId is null && record.FirstSendAttemptUtc is null)
            {
                all.Remove(durableKey);
                Save(all);
            }
        }
    }

    /// <summary>
    /// Retention (F15): records not in <paramref name="keep"/> whose call started and was confirmed before <paramref name="cutoffUtc"/>
    /// are removed when never written, or kept as a tombstone (no number, name, note or text) when written, so a call is never logged twice.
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
                if (record.RemoteEntryId is null)
                    all.Remove(record.DurableKey);
                else if (c.Event.Number.Length > 0 || c.Client.Name.Length > 0 || c.Note.Length > 0 || c.Text.Length > 0 || c.NextStep is not null)
                    all[record.DurableKey] = record with
                    {
                        RejectReason = null,
                        Confirmation = c with { Event = c.Event with { Number = string.Empty }, Client = c.Client with { Name = string.Empty, Detail = null }, Note = string.Empty, Text = string.Empty, NextStep = null }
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

    private Dictionary<string, CompassWriteRecord> Load()
    {
        if (records is not null)
            return records;
        var loaded = new Dictionary<string, CompassWriteRecord>(StringComparer.Ordinal);
        if (File.Exists(filePath))
        {
            List<CompassWriteRecord> list;
            try
            {
                list = JsonSerializer.Deserialize<List<CompassWriteRecord>>(File.ReadAllText(filePath), JsonOptions) ?? [];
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

    private void Save(Dictionary<string, CompassWriteRecord> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        var temp = filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all.Values.ToList(), JsonOptions));
        File.Move(temp, filePath, overwrite: true);
    }
}
