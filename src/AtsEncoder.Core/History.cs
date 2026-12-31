using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AtsEncoder.Core;

/// <summary>One file's result, as the report, History and the CSV show it.</summary>
public sealed record FileResult(
    string SourcePath, string? OutputPath, long BytesBefore, long? BytesAfter, string? Quality, int? SizeLimitMb,
    long? EstBytes, double? Ssim, int Seconds, JobStatus Status, string? Message, int AudioKept, int SubsKept)
{
    public string FileName => Path.GetFileName(SourcePath);
    public string Folder => Path.GetDirectoryName(SourcePath) ?? "";

    /// <summary>Done, or saved over the size limit: there is a copy, so it counts in the size totals.</summary>
    public bool HasOutput => Status is JobStatus.Done or JobStatus.OverSizeLimit && BytesAfter is not null;
    public long? Saved => HasOutput ? BytesBefore - BytesAfter!.Value : null;
    /// <summary>(before − after) ÷ before × 100.</summary>
    public double? SavedPercent => HasOutput && BytesBefore > 0 ? (BytesBefore - BytesAfter!.Value) * 100.0 / BytesBefore : null;

    public string Result => Status switch
    {
        JobStatus.Done => "Done",
        JobStatus.OverSizeLimit => "Over size limit",
        JobStatus.AlreadySmall => "Already compressed",
        JobStatus.NotSupported => "Not supported",
        JobStatus.Failed => "Failed",
        JobStatus.Cancelled => "Cancelled",
        _ => Status.ToString(),
    };

    public string QualityText => Qualities.FromKey(Quality ?? "") is Core.Quality q ? q.DisplayName() : "";

    /// <summary>Extra tracks kept, for the note in History: "2 audio tracks, 1 subtitle kept".</summary>
    public string? TracksNote => AudioKept > 1 || SubsKept > 0
        ? TrackPlanner.Summary(new TrackPlan(new AudioTrack[AudioKept], null, new SubtitleTrack[SubsKept])) : null;

    /// <summary>A finished job's result. Null for a job that hasn't finished (a paused file is recorded when it finishes).</summary>
    public static FileResult? From(Job j)
    {
        if (!j.IsFinished) return null;
        var plan = j.KeptPlan;
        long? est = j.Estimate is { } e && (j.UsedQuality ?? j.Quality) is var q && e.Bytes.TryGetValue(q, out var b) ? b : null;
        return new FileResult(j.SourcePath, j.OutputPath, j.SourceBytes, j.OutputBytes, (j.UsedQuality ?? j.Quality).Key(),
            j.SizeLimitBytes is long l ? (int)(l / Units.MB) : null, est, j.Ssim, (int)Math.Round(j.Elapsed.TotalSeconds),
            j.Status, j.Message, plan.Audio.Count, plan.Subtitles.Count);
    }
}

/// <summary>Totals for a list of results. Sizes count only files that produced a copy, so "before" and "after" compare
/// like with like; skipped and failed files are counted but not added.</summary>
public sealed record ReportTotals(int Files, int Done, int Failed, int Skipped, int Cancelled, long BytesBefore, long BytesAfter, int Seconds)
{
    public long Saved => BytesBefore - BytesAfter;
    public double SavedPercent => BytesBefore > 0 ? Saved * 100.0 / BytesBefore : 0;

    public static ReportTotals From(IEnumerable<FileResult> files)
    {
        var list = files.ToList();
        var withCopy = list.Where(f => f.HasOutput).ToList();
        return new ReportTotals(list.Count, withCopy.Count, list.Count(f => f.Status == JobStatus.Failed),
            list.Count(f => f.Status is JobStatus.AlreadySmall or JobStatus.NotSupported), list.Count(f => f.Status == JobStatus.Cancelled),
            withCopy.Sum(f => f.BytesBefore), withCopy.Sum(f => f.BytesAfter!.Value), list.Sum(f => f.Seconds));
    }
}

/// <summary>One queue in History.</summary>
public sealed record RunSummary(string Id, DateTime StartedUtc, DateTime? FinishedUtc, string Target, bool Cancelled, ReportTotals Totals)
{
    /// <summary>"Maximum", "Under 200 MB" or "Mixed".</summary>
    public string TargetText => Target switch
    {
        "mixed" => "Mixed",
        _ when Target.StartsWith("under ", StringComparison.Ordinal) => $"Under {Target[6..]} MB",
        _ => Qualities.FromKey(Target)?.DisplayName() ?? Target,
    };

    public string ResultText =>
        FinishedUtc is null ? "Didn't finish"
        : Cancelled ? (Totals.Done > 0 ? "Partly done, then stopped" : "Stopped")
        : Totals.Failed > 0 ? $"{Totals.Failed} failed"
        : "Finished";
}

/// <summary>
/// history.db. A run row is written when the queue starts and completed when it ends; each file
/// row as the file finishes, so a crash keeps what was done. Totals always come from SQL sums over the file rows.
/// Never touches video files.
/// </summary>
public sealed class HistoryStore(string path)
{
    public string Path { get; } = path;

    SqliteConnection Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        c.Open();
        Exec(c, """
            PRAGMA foreign_keys = ON;
            CREATE TABLE IF NOT EXISTS run (
              id TEXT PRIMARY KEY, started_utc TEXT, finished_utc TEXT, target TEXT,
              output_mode TEXT, files INTEGER, done INTEGER, failed INTEGER, skipped INTEGER,
              bytes_before INTEGER, bytes_after INTEGER, cancelled INTEGER);
            CREATE TABLE IF NOT EXISTS file_result (
              run_id TEXT REFERENCES run(id) ON DELETE CASCADE, source_path TEXT, output_path TEXT,
              bytes_before INTEGER, bytes_after INTEGER, quality TEXT, size_limit_mb INTEGER, est_bytes INTEGER, ssim REAL,
              seconds INTEGER, status TEXT, message TEXT, audio_kept INTEGER, subs_kept INTEGER);
            CREATE INDEX IF NOT EXISTS file_result_name ON file_result(source_path);
            """);
        return c;
    }

    static void Exec(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    static string Time(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    static DateTime ParseTime(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public void StartRun(string id, DateTime startedUtc, string target, string outputMode)
    {
        using var c = Open();
        Exec(c, "INSERT INTO run (id, started_utc, target, output_mode, files, done, failed, skipped, bytes_before, bytes_after, cancelled) " +
                "VALUES ($id, $t, $target, $mode, 0, 0, 0, 0, 0, 0, 0)",
            ("$id", id), ("$t", Time(startedUtc)), ("$target", target), ("$mode", outputMode));
    }

    public void AddFile(string runId, FileResult f)
    {
        using var c = Open();
        Exec(c, "INSERT INTO file_result VALUES ($run, $src, $out, $before, $after, $q, $lim, $est, $ssim, $sec, $status, $msg, $audio, $subs)",
            ("$run", runId), ("$src", f.SourcePath), ("$out", f.OutputPath), ("$before", f.BytesBefore), ("$after", f.BytesAfter),
            ("$q", f.Quality), ("$lim", f.SizeLimitMb), ("$est", f.EstBytes), ("$ssim", f.Ssim), ("$sec", f.Seconds),
            ("$status", f.Status.ToString()), ("$msg", f.Message), ("$audio", f.AudioKept), ("$subs", f.SubsKept));
    }

    /// <summary>Completes the run row: its counts are copied from the file rows by SQL.</summary>
    public void FinishRun(string runId, DateTime finishedUtc, bool cancelled)
    {
        using var c = Open();
        Exec(c, $"""
            UPDATE run SET finished_utc = $t, cancelled = $c,
              files = (SELECT COUNT(*) FROM file_result WHERE run_id = $id),
              done = (SELECT COUNT(*) FROM file_result WHERE run_id = $id AND {WithCopy}),
              failed = (SELECT COUNT(*) FROM file_result WHERE run_id = $id AND status = 'Failed'),
              skipped = (SELECT COUNT(*) FROM file_result WHERE run_id = $id AND status IN ('AlreadySmall', 'NotSupported')),
              bytes_before = (SELECT COALESCE(SUM(bytes_before), 0) FROM file_result WHERE run_id = $id AND {WithCopy}),
              bytes_after = (SELECT COALESCE(SUM(bytes_after), 0) FROM file_result WHERE run_id = $id AND {WithCopy})
            WHERE id = $id
            """, ("$t", Time(finishedUtc)), ("$c", cancelled ? 1 : 0), ("$id", runId));
    }

    const string WithCopy = "status IN ('Done', 'OverSizeLimit') AND bytes_after IS NOT NULL";
    const string WithCopyF = "f.status IN ('Done', 'OverSizeLimit') AND f.bytes_after IS NOT NULL";

    /// <summary>Runs, newest first, with totals summed by SQL from their file rows. <paramref name="search"/> matches a
    /// file name (not the folder), ignoring case; <paramref name="sinceUtc"/> keeps runs started since then.
    /// Runs with no file rows (a queue that only paused) are left out.</summary>
    public List<RunSummary> Runs(string? search = null, DateTime? sinceUtc = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT r.id, r.started_utc, r.finished_utc, r.target, r.cancelled,
              COUNT(f.run_id),
              SUM(CASE WHEN {WithCopyF} THEN 1 ELSE 0 END),
              SUM(CASE WHEN f.status = 'Failed' THEN 1 ELSE 0 END),
              SUM(CASE WHEN f.status IN ('AlreadySmall', 'NotSupported') THEN 1 ELSE 0 END),
              SUM(CASE WHEN f.status = 'Cancelled' THEN 1 ELSE 0 END),
              COALESCE(SUM(CASE WHEN {WithCopyF} THEN f.bytes_before END), 0),
              COALESCE(SUM(CASE WHEN {WithCopyF} THEN f.bytes_after END), 0),
              COALESCE(SUM(f.seconds), 0)
            FROM run r JOIN file_result f ON f.run_id = r.id
            WHERE ($since IS NULL OR r.started_utc >= $since)
            GROUP BY r.id ORDER BY r.started_utc DESC
            """;
        cmd.Parameters.AddWithValue("$since", sinceUtc is DateTime s ? Time(s) : DBNull.Value);
        var runs = new List<RunSummary>();
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                runs.Add(new RunSummary(r.GetString(0), ParseTime(r.GetString(1)), r.IsDBNull(2) ? null : ParseTime(r.GetString(2)),
                    r.IsDBNull(3) ? "" : r.GetString(3), !r.IsDBNull(4) && r.GetInt64(4) != 0,
                    new ReportTotals(r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt64(10), r.GetInt64(11), r.GetInt32(12))));
        if (string.IsNullOrWhiteSpace(search)) return runs;
        // Matched in .NET: SQLite's LIKE ignores case for English letters only.
        var term = search.Trim();
        var matching = new HashSet<string>();
        using (var names = c.CreateCommand())
        {
            names.CommandText = "SELECT DISTINCT run_id, source_path FROM file_result";
            using var r = names.ExecuteReader();
            while (r.Read())
                if (System.IO.Path.GetFileName(r.GetString(1)).Contains(term, StringComparison.CurrentCultureIgnoreCase)) matching.Add(r.GetString(0));
        }
        return runs.Where(x => matching.Contains(x.Id)).ToList();
    }

    public List<FileResult> Files(string runId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT source_path, output_path, bytes_before, bytes_after, quality, size_limit_mb, est_bytes, ssim, seconds, " +
                          "status, message, audio_kept, subs_kept FROM file_result WHERE run_id = $id ORDER BY rowid";
        cmd.Parameters.AddWithValue("$id", runId);
        var list = new List<FileResult>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FileResult(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetInt64(6),
                r.IsDBNull(7) ? null : r.GetDouble(7), r.GetInt32(8),
                Enum.TryParse<JobStatus>(r.GetString(9), out var st) ? st : JobStatus.Failed, r.IsDBNull(10) ? null : r.GetString(10),
                r.GetInt32(11), r.GetInt32(12)));
        return list;
    }

    /// <summary>Clear history: deletes every row. Never touches video files.</summary>
    public void Clear()
    {
        using var c = Open();
        Exec(c, "DELETE FROM file_result; DELETE FROM run;");
    }

    /// <summary>What a queue aimed for: one quality's key, "under N" for one size limit, else "mixed".</summary>
    public static string TargetOf(IEnumerable<Job> jobs)
    {
        var targets = jobs.Select(j => j.SizeLimitBytes is long l ? $"under {l / Units.MB}" : j.Quality.Key()).Distinct().ToList();
        return targets.Count == 1 ? targets[0] : "mixed";
    }
}

/// <summary>The CSV export: UTF-8 with BOM so Excel shows Bangla names, RFC 4180 quoting, sizes in MB.</summary>
public static class ReportCsv
{
    public static readonly string[] Header =
        ["File", "Folder", "Before (MB)", "After (MB)", "Saved (MB)", "Saved (%)", "Quality", "Size limit (MB)", "Estimated (MB)",
         "SSIM", "Time (s)", "Result", "Details"];

    /// <summary>"ATS Encoder report 2026-12-17 1521.csv"</summary>
    public static string DefaultName(DateTime local) => $"ATS Encoder report {local.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}.csv";

    public static string Build(IEnumerable<FileResult> files)
    {
        var sb = new StringBuilder();
        Line(sb, Header);
        foreach (var f in files)
            Line(sb, [
                f.FileName, f.Folder, Mb(f.BytesBefore), Mb(f.BytesAfter), Mb(f.Saved),
                f.SavedPercent is double p ? p.ToString("0.0", CultureInfo.InvariantCulture) : "",
                f.QualityText, f.SizeLimitMb?.ToString(CultureInfo.InvariantCulture) ?? "", Mb(f.EstBytes),
                f.Ssim is double s ? s.ToString("0.0000", CultureInfo.InvariantCulture) : "",
                f.Seconds.ToString(CultureInfo.InvariantCulture), f.Result,
                string.Join(" ", new[] { f.Message, f.TracksNote is { } t ? t + "." : null }.Where(x => !string.IsNullOrEmpty(x))),
            ]);
        return sb.ToString();
    }

    public static void Write(IEnumerable<FileResult> files, string path) =>
        File.WriteAllText(path, Build(files), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    static string Mb(long? bytes) => bytes is long b ? (b / (double)Units.MB).ToString("0.0", CultureInfo.InvariantCulture) : "";

    static void Line(StringBuilder sb, IEnumerable<string> cells)
    {
        sb.Append(string.Join(",", cells.Select(Quote)));
        sb.Append("\r\n");
    }

    /// <summary>RFC 4180: a cell with a comma, quote or line break is quoted, and its quotes doubled.</summary>
    public static string Quote(string cell) =>
        cell.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + cell.Replace("\"", "\"\"") + "\"" : cell;
}
