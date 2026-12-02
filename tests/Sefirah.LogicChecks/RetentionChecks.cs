// Synthetic files in a temp folder only; never touches Documents\Sefirah.
using Sefirah.Utils;

static class RetentionChecks
{
    public static void Run(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        check("retention 0 never expires", !ExportRetention.IsExpired(now.AddYears(-20), 0, now));
        check("row exactly at cutoff is kept", !ExportRetention.IsExpired(now.AddDays(-30), 30, now));
        check("row just older than cutoff expires", ExportRetention.IsExpired(now.AddDays(-30).AddTicks(-1), 30, now));
        check("recent row is kept", !ExportRetention.IsExpired(now.AddDays(-1), 30, now));

        var dir = Path.Combine(Path.GetTempPath(), "sefirah-retention-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string Touch(string name, DateTimeOffset written)
            {
                var p = Path.Combine(dir, name);
                File.WriteAllText(p, "x");
                File.SetLastWriteTimeUtc(p, written.UtcDateTime);
                return p;
            }
            var oldJson = Touch("call-log.json", now.AddDays(-31));
            var edgeCsv = Touch("call-log.csv", now.AddDays(-30));
            var oldTmp = Touch("call-log.csv.tmp", now.AddDays(-40));
            var unrelated = Touch("notes.txt", now.AddDays(-400));

            check("retention 0 deletes no export file", ExportRetention.PurgeExportFiles(dir, 0, now) == 0 && File.Exists(oldJson));
            var deleted = ExportRetention.PurgeExportFiles(dir, 30, now);
            check("purge deletes expired export files", deleted == 2 && !File.Exists(oldJson) && !File.Exists(oldTmp));
            check("purge keeps export file at cutoff", File.Exists(edgeCsv));
            check("purge never touches unrelated files", File.Exists(unrelated));
            check("purge of missing folder is a no-op", ExportRetention.PurgeExportFiles(Path.Combine(dir, "missing"), 30, now) == 0);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        // CSV injection guard for untrusted contact names
        check("csv plain name unchanged", CsvSafety.Cell("Jan Novák") == "Jan Novák");
        check("csv null is empty", CsvSafety.Cell(null) == "");
        check("csv equals neutralised", CsvSafety.Cell("=HYPERLINK(\"http://x\")") == "\"'=HYPERLINK(\"\"http://x\"\")\"");
        check("csv plus neutralised", CsvSafety.Cell("+420 Jan") == "'+420 Jan");
        check("csv minus neutralised", CsvSafety.Cell("-2+3") == "'-2+3");
        check("csv at neutralised", CsvSafety.Cell("@SUM(A1)") == "'@SUM(A1)");
        check("csv tab neutralised", CsvSafety.Cell("\t=1") == "'\t=1");
        check("csv CR neutralised and quoted", CsvSafety.Cell("\r=1") == "\"'\r=1\"");
        check("csv comma quoted", CsvSafety.Cell("Novák, Jan") == "\"Novák, Jan\"");
        check("csv inner formula char kept", CsvSafety.Cell("Jan =1") == "Jan =1");
    }
}
