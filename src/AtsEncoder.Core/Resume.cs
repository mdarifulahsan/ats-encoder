namespace AtsEncoder.Core;

/// <summary>
/// The saved progress of a half-finished compression, kept in queue.json so a paused file, or one
/// interrupted by a crash or power cut, continues where it stopped. The video is encoded in chunks of about
/// <see cref="FfmpegEngine.SegmentSec"/> seconds into <see cref="WorkDir"/>; only finished chunks are listed here.
/// </summary>
public sealed class ResumeState
{
    /// <summary>Hidden folder next to the planned copy ("&lt;copy&gt;.parts") that holds the chunks and the audio.</summary>
    public required string WorkDir { get; set; }
    public Quality Quality { get; set; }
    public VideoEncoder Encoder { get; set; }
    /// <summary>The size limit the run started with: a different limit starts again.</summary>
    public long? SizeLimitBytes { get; set; }
    /// <summary>The original as it was: if it changes, the chunks no longer match it and the file starts again.</summary>
    public long SourceBytes { get; set; }
    public DateTime SourceModifiedUtc { get; set; }
    /// <summary>The tracks the run keeps (the audio pass depends on them): a different choice starts again. Null in
    /// progress saved before version 2, which kept the main audio track only.</summary>
    public TrackChoice? Tracks { get; set; }
    public bool AudioDone { get; set; }
    public bool VideoDone { get; set; }
    public List<DoneSegment> Segments { get; set; } = [];
    /// <summary>Try number in size mode, and the larger copy kept from an earlier try, if any.</summary>
    public int TryNumber { get; set; } = 1;
    public string? FallbackPath { get; set; }
    public Quality FallbackQuality { get; set; }
    public VideoEncoder FallbackEncoder { get; set; }

    /// <summary>Seconds of video in finished chunks: where the next run starts.</summary>
    public double DoneSeconds => Segments.Count == 0 ? 0 : Segments[^1].ResumeAt;

    /// <summary>Share of the video already compressed (0–1), for the row and the progress bar.</summary>
    public double DoneShare(double durationSec) => durationSec > 0 ? Math.Clamp(DoneSeconds / durationSec, 0, 1) : 0;

    /// <summary>Chunks, audio and the kept copy are all still on disk as recorded, and the original is unchanged.</summary>
    public bool StillValid(string sourcePath)
    {
        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists || fi.Length != SourceBytes || fi.LastWriteTimeUtc != SourceModifiedUtc) return false;
            if (!Directory.Exists(WorkDir)) return false;
            if (AudioDone && !File.Exists(Path.Combine(WorkDir, FfmpegEngine.AudioFile))) return false;
            foreach (var s in Segments)
            {
                var f = new FileInfo(Path.Combine(WorkDir, s.File));
                if (!f.Exists || f.Length != s.Bytes) return false;
            }
            return FallbackPath is null || File.Exists(FallbackPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Forgets the chunks and audio (a new quality or encoder starts from the beginning). Keeps the kept copy.</summary>
    public void ResetParts()
    {
        Segments.Clear();
        AudioDone = false;
        VideoDone = false;
        DeleteWorkDir();
        Directory.CreateDirectory(WorkDir);
        HideFolder(WorkDir);
    }

    public void DeleteWorkDir()
    {
        for (int i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, recursive: true); return; }
            catch (IOException) { Thread.Sleep(200); } // ffmpeg may still be closing a chunk
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    public static void HideFolder(string dir)
    {
        try { File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A finished chunk: its file, its size (to spot a damaged file), and the time just after its last frame,
/// where the next chunk starts.</summary>
public sealed record DoneSegment(string File, long Bytes, double ResumeAt);
