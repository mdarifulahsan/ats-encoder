using System.Diagnostics;
using System.Globalization;

namespace AtsEncoder.Core;

/// <summary>Progress of a whole file: encoding is 0–80%, the quality check 80–100%.</summary>
public readonly record struct JobProgress(double Fraction, Stage Stage, double EncodedVideoSeconds);

/// <summary>Runs one file through encoding, the quality check and any retries. Call it on the UI thread: it changes the Job.</summary>
public sealed class JobRunner(IMediaEngine engine)
{
    public const string MsgCancelled = "Cancelled. Nothing was saved.";
    public const string MsgAlreadySmall = "This video is already well compressed. A copy wouldn't be smaller.";
    public const string MsgFolder = "Can't save to this folder. Choose another Save to folder.";

    /// <summary>Free bytes on the drive of a folder. Replaceable in tests.</summary>
    public Func<string, long?> FreeSpace { get; init; } = DefaultFreeSpace;

    /// <summary>Returns the estimate for a job, running it now if needed.</summary>
    public Func<Job, CancellationToken, Task<SizeEstimate?>>? EnsureEstimate { get; init; }

    /// <summary>Called whenever temporary paths change, so queue.json can record them.</summary>
    public Action? TempPathsChanged { get; init; }

    /// <summary>The encoder a new job starts with (the setting, when the graphics chip works). A graphics-chip job
    /// that errors or fails the quality check is done again on the processor.</summary>
    public Func<VideoEncoder> Encoder { get; init; } = () => VideoEncoder.Processor;

    /// <summary>True when the stop that is under way is a pause: the finished chunks are kept for later.</summary>
    public Func<bool> Pausing { get; init; } = () => false;

    public const string MsgPaused = "Paused. Press Resume to continue where it stopped.";

    /// <summary>The tracks a job keeps when it starts: its own choice, or Settings'.</summary>
    public Func<Job, TrackChoice> ResolveTracks { get; init; } = j => j.Tracks ?? TrackPlanner.Default(j.Probe!);

    public async Task RunAsync(Job job, string outputFolder, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        job.Started = true;
        job.Attempts.Clear();
        job.TryNumber = 1;
        job.Progress = 0;
        job.Message = null;
        string? tmp = null, fallback = null;
        Quality fallbackQuality = Quality.Maximum;
        VideoEncoder fallbackEncoder = VideoEncoder.Processor;
        Log.Write($"Job: {job.SourcePath} ({Units.Size(job.SourceBytes)}), " +
                  (job.IsSizeMode ? $"size limit {job.SizeLimitBytes / Units.MB} MB" : $"quality {job.Quality.DisplayName()}"));
        try
        {
            // Never compress our own output again: it would be a copy of a copy, losing quality for little saving.
            if (job.IsOwnOutput || job.Probe?.AtsTag is not null) { DiscardResume(job); RefuseOwnOutput(job); return; }

            // 1. Re-check the source.
            var fi = new FileInfo(job.SourcePath);
            if (!fi.Exists) { DiscardResume(job); Finish(job, JobStatus.Failed, "The original file can't be found. It may have been moved or deleted."); return; }
            if (fi.Length != job.SourceBytes || fi.LastWriteTimeUtc != job.SourceModifiedUtc || job.Probe is null)
            {
                job.Status = JobStatus.Probing;
                job.SourceBytes = fi.Length;
                job.SourceModifiedUtc = fi.LastWriteTimeUtc;
                job.Estimate = null;
                var pr = await engine.ProbeAsync(job.SourcePath, ct);
                job.Probe = pr.Info;
                if (!pr.Supported) { DiscardResume(job); Finish(job, JobStatus.NotSupported, pr.Refusal); return; }
                if (pr.Info!.AtsTag is not null) { DiscardResume(job); RefuseOwnOutput(job); return; }
            }
            var probe = job.Probe!;
            job.KeptTracks = ResolveTracks(job);
            Log.Write($"  tracks: {TrackPlanner.Summary(job.KeptPlan)}" + (job.Tracks is null ? "" : " (chosen for this file)"));
            Log.Write($"  probe: {probe.VideoCodec} {probe.Width}x{probe.Height}, {probe.AvgFps:0.###} fps, {probe.DurationSec:0.###} s, " +
                      $"{probe.PixFmt}, rotation {probe.Rotation}, {probe.Audio.Count} audio, {probe.Subtitles.Count} subtitles");

            // 2. Output folder and disk space.
            if (!TryPrepareFolder(outputFolder)) { DiscardResume(job); Finish(job, JobStatus.Failed, MsgFolder); return; }

            // A paused or interrupted run continues with its chunks if nothing it depends on has changed:
            // the original, the chosen quality or size limit, and the files on disk.
            var resume = job.Resume;
            bool resuming = resume is not null && resume.StillValid(job.SourcePath) && resume.SizeLimitBytes == job.SizeLimitBytes
                && (job.IsSizeMode || resume.Quality == job.Quality)
                && TrackPlanner.Same(resume.Tracks ?? TrackPlanner.Default(probe), job.KeptTracks)
                && Path.GetDirectoryName(resume.WorkDir) is string wd && string.Equals(Path.GetFullPath(wd), Path.GetFullPath(outputFolder), StringComparison.OrdinalIgnoreCase);
            if (resume is not null && !resuming)
            {
                Log.Write("  the saved progress no longer matches (the original, the choice, the tracks or the Save to folder changed): starting again");
                DiscardResume(job);
            }

            var encoder = Encoder();
            Quality start;
            string planned;
            if (resuming)
            {
                encoder = resume!.Encoder;
                start = resume.Quality;
                job.TryNumber = resume.TryNumber;
                planned = resume.WorkDir[..^PartsSuffix.Length];
                if (resume.FallbackPath is not null)
                {
                    fallback = resume.FallbackPath;
                    fallbackQuality = resume.FallbackQuality;
                    fallbackEncoder = resume.FallbackEncoder;
                }
                job.Progress = resume.DoneShare(probe.DurationSec) * 0.8;
                Log.Write($"  resuming at {resume.DoneSeconds:0.###} s of {probe.DurationSec:0.###} s");
            }
            else
            {
                if (DiskMessage(outputFolder, job.SourceBytes) is string disk) { Finish(job, JobStatus.Failed, disk); return; }

                // The estimate tells whether the video is already compressed, and size mode needs it to
                // pick where to start. One measured with the other encoder doesn't count.
                if (job.Estimate is not null && job.Estimate.Encoder != encoder) job.Estimate = null;
                if (job.Estimate is null && EnsureEstimate is not null)
                {
                    job.Status = JobStatus.Probing;
                    job.Estimating = true;
                    try { job.Estimate = await EnsureEstimate(job, ct); }
                    finally { job.Estimating = false; }
                    if (job.Estimate is null) job.EstimateFailed = true;
                }
                ct.ThrowIfCancellationRequested();
                if (AlreadyCompressed.Looks(job))
                {
                    Log.Write($"  already compressed: estimated saving {AlreadyCompressed.EstimatedSaving(job):P0}, skipped");
                    Finish(job, JobStatus.AlreadySmall, AlreadyCompressed.Message(job));
                    return;
                }
                start = job.SizeLimitBytes is long lim ? SizeMath.PickStart(job.Estimate, lim) : job.Quality;

                // 3. Plan the temporary paths, next to the final file.
                planned = OutputNamer.FreePath(outputFolder, job.SourcePath, start);
                resume = new ResumeState
                {
                    WorkDir = planned + PartsSuffix, Quality = start, Encoder = encoder, SizeLimitBytes = job.SizeLimitBytes, Tracks = job.KeptTracks,
                    SourceBytes = job.SourceBytes, SourceModifiedUtc = job.SourceModifiedUtc,
                };
                resume.ResetParts();
                job.Resume = resume;
                PartsChanged(job);
            }
            tmp = planned + OutputNamer.PartSuffix;
            var fallbackPath = planned + OutputNamer.FallbackSuffix;

            for (Quality q = start; ;)
            {
                // 4. Encode. A new quality or encoder starts its chunks from the beginning.
                if (resume.Quality != q || resume.Encoder != encoder)
                {
                    resume.Quality = q;
                    resume.Encoder = encoder;
                    resume.ResetParts();
                    job.Progress = 0;
                }
                resume.TryNumber = job.TryNumber;
                Delete(job, tmp); // a joined copy from before a pause is quick to make again
                Track(job, tmp);
                job.Status = JobStatus.Compressing;
                var attemptWatch = Stopwatch.StartNew();
                var stageProgress = new Progress<StageProgress>(p => OnStage(job, p, progress));
                var enc = await engine.EncodeAsync(job, q, encoder, tmp, resume, () => PartsChanged(job), stageProgress, ct, Pausing);
                if (!enc.Ok && encoder != VideoEncoder.Processor)
                {
                    // A driver or hardware problem: the processor can still do it.
                    Log.Write($"  the {encoder.DisplayName()} stopped ({enc.Error}); compressing on the processor instead");
                    encoder = VideoEncoder.Processor;
                    job.TryNumber++;
                    continue;
                }
                if (!enc.Ok)
                {
                    Delete(job, tmp); Delete(job, fallback); DiscardResume(job);
                    Finish(job, JobStatus.Failed, $"The encoder stopped: {enc.Error}. The original is unchanged.");
                    return;
                }
                job.Attempts.Add(new Attempt(q, enc.Bytes, null, attemptWatch.Elapsed, encoder));
                Log.Write($"  attempt {job.TryNumber} at {q.DisplayName()} on the {encoder.DisplayName()}: {Units.Size(enc.Bytes)} in {attemptWatch.Elapsed:hh\\:mm\\:ss}");

                // 5. Check the result.
                if (enc.Bytes >= job.SourceBytes)
                {
                    Delete(job, tmp); Delete(job, fallback); DiscardResume(job);
                    Finish(job, JobStatus.AlreadySmall, MsgAlreadySmall);
                    return;
                }
                bool over = job.SizeLimitBytes is long limit && enc.Bytes > limit;
                if (over && q != Quality.Smallest)
                {
                    Delete(job, fallback);
                    File.Move(tmp, fallbackPath, overwrite: false);
                    Untrack(job, tmp);
                    fallback = fallbackPath;
                    fallbackQuality = q;
                    fallbackEncoder = encoder;
                    resume.FallbackPath = fallback;
                    resume.FallbackQuality = q;
                    resume.FallbackEncoder = encoder;
                    Track(job, fallback);
                    if (DiskMessage(outputFolder, job.SourceBytes) is string d2)
                    {
                        Delete(job, fallback); DiscardResume(job);
                        Finish(job, JobStatus.Failed, d2);
                        return;
                    }
                    job.TryNumber++;
                    q = q.Next()!.Value;
                    continue;
                }

                // 6. Verify.
                job.Status = JobStatus.CheckingQuality;
                var check = await engine.VerifyAsync(job, tmp, stageProgress, ct);
                if (check.Ok)
                {
                    Delete(job, fallback);
                    Deliver(job, tmp, outputFolder, q, enc.Bytes, check.Ssim, encoder);
                    DiscardResume(job);
                    if (over) Finish(job, JobStatus.OverSizeLimit,
                        $"Saved, but {Units.Size(enc.Bytes)} is over your {Units.Size(job.SizeLimitBytes!.Value)} limit even with Smallest file.");
                    else Finish(job, JobStatus.Done, null);
                    return;
                }
                Delete(job, tmp);
                if (encoder != VideoEncoder.Processor && check.Ssim is not null)
                {
                    // The graphics chip's copy didn't keep enough quality: the processor's copy at the same quality
                    // usually does, so the check's promise holds in fast mode too.
                    Log.Write($"  {check.Reason} Compressing on the processor instead.");
                    encoder = VideoEncoder.Processor;
                    job.TryNumber++;
                    continue;
                }
                var failReason = check.Reason + (check.Ssim is not null && q != Quality.Maximum && fallback is null ? " Try Maximum." : "");
                if (fallback is not null)
                {
                    Log.Write($"  {check.Reason} Checking the larger copy instead.");
                    var fbCheck = await engine.VerifyAsync(job, fallback, stageProgress, ct);
                    if (fbCheck.Ok)
                    {
                        long fbBytes = new FileInfo(fallback).Length;
                        Deliver(job, fallback, outputFolder, fallbackQuality, fbBytes, fbCheck.Ssim, fallbackEncoder);
                        DiscardResume(job);
                        Finish(job, JobStatus.OverSizeLimit,
                            $"Saved at {fallbackQuality.DisplayName()} ({Units.Size(fbBytes)}), over your {Units.Size(job.SizeLimitBytes!.Value)} limit. " +
                            "Smaller settings didn't keep enough quality, so they weren't used.");
                        return;
                    }
                    Delete(job, fallback);
                    failReason = fbCheck.Reason ?? failReason;
                }
                DiscardResume(job);
                Finish(job, JobStatus.Failed, failReason);
                return;
            }
        }
        catch (OperationCanceledException) when (Pausing())
        {
            // Keep the finished chunks, the audio and any larger copy from an earlier try; the joined copy is redone.
            Delete(job, tmp);
            job.Started = false;
            job.Progress = job.Resume is { } r && job.Probe is { } pr ? r.DoneShare(pr.DurationSec) * 0.8 : 0;
            Finish(job, JobStatus.Paused, MsgPaused, keepProgress: true);
            PartsChanged(job);
        }
        catch (OperationCanceledException)
        {
            Delete(job, tmp); Delete(job, fallback); DiscardResume(job);
            Finish(job, JobStatus.Cancelled, MsgCancelled);
        }
        catch (Exception e)
        {
            Delete(job, tmp); Delete(job, fallback); DiscardResume(job);
            Log.Write($"  error: {e}");
            Finish(job, JobStatus.Failed, "Something went wrong. The original is unchanged. Details are in the log.");
        }
        finally
        {
            job.Elapsed = sw.Elapsed;
            Log.Write($"  result: {job.Status}{(job.Message is null ? "" : " – " + job.Message)}" +
                      (job.Status == JobStatus.Paused && job.Resume is { } rs ? $" at {rs.DoneSeconds:0.###} s, {rs.Segments.Count} chunks kept" : "") +
                      (job.OutputPath is null ? "" : $" -> {job.OutputPath}") +
                      (job.Estimate is not null && job.UsedQuality is Quality uq && job.Estimate.Bytes.TryGetValue(uq, out var est)
                          ? $" (estimated {Units.Size(est)})" : ""));
        }
    }

    /// <summary>The chunk folder is the planned copy's name plus this, so it sits next to it.</summary>
    public const string PartsSuffix = ".parts";

    void PartsChanged(Job job)
    {
        job.Notify(nameof(Job.Resume));
        TempPathsChanged?.Invoke();
    }

    /// <summary>Deletes the chunks and forgets the saved progress.</summary>
    void DiscardResume(Job job)
    {
        if (job.Resume is not { } r) return;
        r.DeleteWorkDir();
        job.Resume = null;
        TempPathsChanged?.Invoke();
    }

    void Deliver(Job job, string temp, string folder, Quality q, long bytes, double? ssim, VideoEncoder encoder)
    {
        job.UsedEncoder = encoder;
        var final = OutputNamer.Deliver(temp, folder, job.SourcePath, q, job.TempPaths);
        Untrack(job, temp);
        job.OutputPath = final;
        job.OutputBytes = bytes;
        job.UsedQuality = q;
        job.Ssim = ssim;
        if (job.Attempts.Count > 0 && job.Attempts.FindLastIndex(a => a.Quality == q && a.Encoder == encoder) is int i and >= 0)
            job.Attempts[i] = job.Attempts[i] with { Ssim = ssim };
    }

    static void RefuseOwnOutput(Job job)
    {
        job.IsOwnOutput = true;
        Finish(job, JobStatus.NotSupported, OutputNamer.AlreadyEncodedMessage(job.SourcePath, job.Probe?.AtsTag));
        Log.Write("  already compressed by ATS Encoder, not compressed again");
    }

    static void Finish(Job job, JobStatus status, string? message, bool keepProgress = false)
    {
        job.Message = message;
        if (!keepProgress) job.Progress = status is JobStatus.Done or JobStatus.OverSizeLimit ? 1 : 0;
        job.Status = status;
    }

    static void OnStage(Job job, StageProgress p, IProgress<JobProgress>? progress)
    {
        double f = p.Stage == Stage.Encoding ? p.Fraction * 0.8 : 0.8 + p.Fraction * 0.2;
        job.Progress = f;
        progress?.Report(new JobProgress(f, p.Stage, p.VideoSeconds));
    }

    void Track(Job job, string path) { if (!job.TempPaths.Contains(path)) job.TempPaths.Add(path); TempPathsChanged?.Invoke(); }
    void Untrack(Job job, string path) { job.TempPaths.Remove(path); TempPathsChanged?.Invoke(); }

    void Delete(Job job, string? path)
    {
        if (path is null) return;
        for (int i = 0; i < 10; i++)
        {
            try { if (File.Exists(path)) File.Delete(path); break; }
            catch (IOException) { Thread.Sleep(200); } // ffmpeg may still be closing it
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
        Untrack(job, path);
    }

    static bool TryPrepareFolder(string folder)
    {
        try { Directory.CreateDirectory(folder); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    string? DiskMessage(string folder, long needed)
    {
        if (FreeSpace(folder) is not long free || free >= needed) return null;
        var drive = Path.GetPathRoot(Path.GetFullPath(folder))?.TrimEnd('\\') ?? folder;
        return $"Not enough space on drive {drive}. Free up {Units.Size(needed - free)} or choose another Save to folder.";
    }

    public static long? DefaultFreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    public static string FormatSsim(double? s) => s is double v ? v.ToString("0.000", CultureInfo.CurrentCulture) : "–";
}
