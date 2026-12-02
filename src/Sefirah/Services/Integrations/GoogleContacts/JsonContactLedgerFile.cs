using System.Globalization;
using System.Text.Json;

namespace Sefirah.Services.Integrations.GoogleContacts;

/// <summary>
/// The ledger file could not be parsed. The file is left untouched and a <c>.bad</c> copy is kept; nothing is created or undone
/// until a person checks Google Contacts and removes or repairs the file (an empty ledger would allow a duplicate create).
/// </summary>
public sealed class ContactLedgerCorruptException(string backupPath)
    : IOException("Google Contacts ledger file is corrupt; it was not overwritten.")
{
    public string BackupPath { get; } = backupPath;
}

/// <summary>
/// Ledger of contacts this app created (hashed identity keys + resourceNames) as a JSON file. Same policy as the call outbox and
/// call-writes store: I/O errors propagate, and a corrupt file is never read as empty or overwritten (see
/// <see cref="ContactLedgerCorruptException"/>). The service maps both to Unavailable/Failed "LEDGER" and creates nothing.
/// </summary>
public sealed class JsonContactLedgerFile(string filePath, TimeProvider? timeProvider = null) : IContactLedgerStore
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private readonly object sync = new();
    private string? backupPath;

    public IReadOnlyList<ContactLedgerEntry> Load()
    {
        lock (sync)
        {
            if (!File.Exists(filePath))
                return [];
            var text = File.ReadAllText(filePath);
            try
            {
                return JsonSerializer.Deserialize(text, ContactLedgerJsonContext.Default.ListContactLedgerEntry)
                    ?? throw new JsonException("Ledger file holds no list.");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                if (backupPath is null)
                {
                    var backup = $"{filePath}.{time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.bad";
                    File.Copy(filePath, backup, overwrite: true);
                    backupPath = backup;
                }
                throw new ContactLedgerCorruptException(backupPath);
            }
        }
    }

    public void Save(IReadOnlyList<ContactLedgerEntry> entries)
    {
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            var temp = filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries.ToList(), ContactLedgerJsonContext.Default.ListContactLedgerEntry));
            File.Move(temp, filePath, overwrite: true);
        }
    }
}

/// <summary>Source-generated (trim-safe) serializer for the ledger file.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(List<ContactLedgerEntry>))]
internal sealed partial class ContactLedgerJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
