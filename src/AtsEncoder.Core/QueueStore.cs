using System.Text.Json;

namespace AtsEncoder.Core;

public sealed record SavedJob(Guid Id, string SourcePath, bool Ticked, string Quality, long? SizeLimitBytes,
    JobStatus Status, string? OutputPath, string? Message, List<string> TempPaths, ResumeState? Resume = null,
    TrackChoice? Tracks = null);

public sealed record SavedQueue(int Schema, List<SavedJob> Jobs);

/// <summary>queue.json: the list, each job's settings and status, and temp paths.
/// Version 1 uses it to delete leftover temporary files after a crash; version 2 resumes from it.</summary>
public static class QueueStore
{
    public static void Save(IEnumerable<Job> jobs, string? path = null)
    {
        var q = new SavedQueue(1, jobs.Select(j => new SavedJob(j.Id, j.SourcePath, j.Ticked, j.Quality.Key(), j.SizeLimitBytes,
            j.Status, j.OutputPath, j.Message, [.. j.TempPaths], j.Resume, j.Tracks)).ToList());
        try { JsonFile.Write(path ?? AppPaths.Queue, q); }
        catch (IOException e) { Log.Write($"Could not save queue.json: {e.Message}"); }
        catch (UnauthorizedAccessException e) { Log.Write($"Could not save queue.json: {e.Message}"); }
    }

    public static SavedQueue? Load(string? path = null)
    {
        path ??= AppPaths.Queue;
        try { return File.Exists(path) ? JsonSerializer.Deserialize<SavedQueue>(File.ReadAllText(path), JsonFile.Options) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Deletes temporary files recorded in queue.json that are still on disk. Never touches other files.
    /// Files a resumable job still needs (its chunks and the larger copy from an earlier try) are kept for
    /// <see cref="QueueManager.RestoreResumable"/>; the joined copy of one is not needed and goes.</summary>
    public static int CleanupTemps(string? path = null)
    {
        int n = 0;
        var jobs = Load(path)?.Jobs ?? [];
        var keep = jobs.Where(j => j.Resume?.FallbackPath is not null).Select(j => j.Resume!.FallbackPath!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in jobs.SelectMany(j => j.TempPaths))
        {
            if (keep.Contains(t)) continue;
            if (!t.EndsWith(OutputNamer.PartSuffix, StringComparison.OrdinalIgnoreCase)) continue;
            try { if (File.Exists(t)) { File.Delete(t); n++; Log.Write($"Deleted leftover temporary file {t}"); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    /// <summary>Deletes right-click path files older than a day.</summary>
    public static void CleanupPathFiles()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path.GetTempPath(), "ats-*.txt"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) File.Delete(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
