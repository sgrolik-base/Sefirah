using System.Runtime.ExceptionServices;

namespace Sefirah.Utils;

/// <summary>
/// Retention for the call-history export (F15). 0 days = keep (the behaviour before this setting existed).
/// Only the export's own files are ever deleted; the app database and phone history are never touched.
/// </summary>
public static class ExportRetention
{
    public static readonly string[] ExportFileNames =
        ["call-log.json", "call-log.csv", "call-log.json.tmp", "call-log.csv.tmp"];

    /// <summary>The retention values offered in Settings. 0 = keep.</summary>
    public static readonly int[] SupportedDays = [0, 30, 90, 365];

    /// <summary>Maps any value outside <see cref="SupportedDays"/> (e.g. a hand-edited settings file) to 0 = keep.</summary>
    public static int Normalize(int retentionDays) => Array.IndexOf(SupportedDays, retentionDays) >= 0 ? retentionDays : 0;

    /// <summary>True when <paramref name="timestamp"/> is strictly older than now - retentionDays.</summary>
    public static bool IsExpired(DateTimeOffset timestamp, int retentionDays, DateTimeOffset now)
    {
        retentionDays = Normalize(retentionDays);
        return retentionDays > 0 && timestamp < now.AddDays(-retentionDays);
    }

    /// <summary>
    /// With a retention limit set: when the export is off, deletes all export files in <paramref name="folder"/> (they are only
    /// stale data then); when it is on, deletes those last written before the cutoff. Tries every file; the first IO or access
    /// error is rethrown after the others were handled. Returns how many were deleted.
    /// </summary>
    public static int PurgeExportFiles(string folder, int retentionDays, DateTimeOffset now, bool exportEnabled = true)
    {
        retentionDays = Normalize(retentionDays);
        if (retentionDays <= 0 || !Directory.Exists(folder))
            return 0;

        var deleted = 0;
        Exception? firstError = null;
        foreach (var name in ExportFileNames)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path))
                continue;
            if (exportEnabled && !IsExpired(new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero), retentionDays, now))
                continue;
            try
            {
                File.Delete(path);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                firstError ??= ex;
            }
        }
        if (firstError is not null)
            ExceptionDispatchInfo.Throw(firstError);
        return deleted;
    }
}
