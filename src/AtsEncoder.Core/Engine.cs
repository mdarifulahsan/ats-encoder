using System.Globalization;

namespace AtsEncoder.Core;

public enum Stage { Encoding, Checking, Estimating }

/// <summary>Progress of one stage: share done (0–1) and seconds of video processed so far.</summary>
public readonly record struct StageProgress(Stage Stage, double Fraction, double VideoSeconds);

public sealed record EncodeResult(bool Ok, long Bytes, string? Error);

public sealed record VerifyResult(bool Ok, double? Ssim, string? Reason);

/// <summary>What the pipeline needs from ffmpeg. The real one is <see cref="FfmpegEngine"/>; tests use a fake.</summary>
public interface IMediaEngine
{
    Task<ProbeResult> ProbeAsync(string path, CancellationToken ct);
    /// <summary>Compresses into <paramref name="output"/>, resumably: finished parts are recorded in
    /// <paramref name="parts"/>, and <paramref name="partsChanged"/> is called (on the caller's thread) after each one.</summary>
    /// <paramref name="finishChunkOnStop"/>, read when <paramref name="ct"/> is cancelled: true for a pause, so the chunk
    /// being written is finished and kept instead of thrown away.
    Task<EncodeResult> EncodeAsync(Job job, Quality q, VideoEncoder encoder, string output, ResumeState parts, Action partsChanged,
        IProgress<StageProgress>? progress, CancellationToken ct, Func<bool>? finishChunkOnStop = null);
    Task<VerifyResult> VerifyAsync(Job job, string output, IProgress<StageProgress>? progress, CancellationToken ct);
    Task<SizeEstimate?> EstimateAsync(string path, ProbeInfo probe, VideoEncoder encoder, Func<bool> busy, IProgress<EstimateProgress>? progress, CancellationToken ct);
}

public sealed class FfmpegEngine(Tools tools, string appVersion, Func<bool> lowPriority) : IMediaEngine
{
    public const double MinSsim = 0.98;

    public async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct)
    {
        var json = new System.Text.StringBuilder();
        var r = await ProcessRunner.RunAsync(tools.Ffprobe, FfmpegArgs.Probe(path), RunPriority.BelowNormal,
            line => { lock (json) json.AppendLine(line); }, null, ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
        {
            Log.Write($"ffprobe failed for {path}: {r.LastError}");
            return new ProbeResult(null, ProbeParser.MsgUnreadable);
        }
        lock (json) return ProbeParser.Parse(json.ToString());
    }

    /// <summary>A JPEG still for the preview, or null if ffmpeg could not make one. Uses the app's temp folder
    /// and removes the file once it has been read.</summary>
    public async Task<byte[]?> ThumbnailAsync(string path, double durationSec, int box, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.Temp);
        var output = Path.Combine(AppPaths.Temp, "thumb-" + Guid.NewGuid().ToString("N") + ".jpg");
        try
        {
            var r = await ProcessRunner.RunAsync(tools.Ffmpeg, FfmpegArgs.Thumbnail(path, durationSec, box, output),
                RunPriority.BelowNormal, null, null, ct).ConfigureAwait(false);
            if (r.ExitCode != 0 || !File.Exists(output))
            {
                Log.Write($"Thumbnail failed for {path}: {r.LastError}");
                return null;
            }
            return await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The exact frame <paramref name="seconds"/> into the video (from its first frame) as PNG bytes, at full
    /// size, or null if ffmpeg couldn't make one. Moments past the last frame give the last frame. Reads the file only.</summary>
    public async Task<byte[]?> ExactFrameAsync(string path, ProbeInfo probe, double seconds, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.Temp);
        var output = Path.Combine(AppPaths.Temp, "frame-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            // Not past the end: half a frame before the last frame's start at most.
            double frame = probe.AvgFps > 0 ? 1 / probe.AvgFps : 0.04;
            double t = Math.Clamp(seconds, 0, Math.Max(0, probe.DurationSec - frame * 1.5));
            foreach (var at in new[] { t, Math.Max(0, t - 1) }) // a short or damaged end can give no frame: try a second earlier
            {
                var r = await ProcessRunner.RunAsync(tools.Ffmpeg, FfmpegArgs.ExactFrame(path, probe.VideoStartSec + at, output),
                    RunPriority.Normal, null, null, ct).ConfigureAwait(false);
                if (r.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
                    return await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
                Log.Write($"Exact frame at {at:0.###} s failed for {path}: {r.LastError}");
            }
            return null;
        }
        finally { TryDelete(output); }
    }

    /// <summary>Plays both files in step, for the comparison window (<see cref="PairPlayback"/>).</summary>
    public Task<int> PlayPairAsync(string original, ProbeInfo po, string copy, ProbeInfo pc, double seconds,
        Func<double, byte[], Task> show, CancellationToken ct) =>
        PairPlayback.RunAsync(tools, original, po, copy, pc, seconds, show, ct);

    /// <summary>Seconds of video in each chunk: at most this much work is redone after a pause or crash.</summary>
    public const double SegmentSec = 30;

    /// <summary>How long a pause waits for ffmpeg to close the chunk it is writing before stopping it anyway.</summary>
    public static readonly TimeSpan PauseGrace = TimeSpan.FromSeconds(60);

    /// <summary>The chunk length in use (<see cref="SegmentSec"/>; tests use shorter chunks).</summary>
    public double SegmentSeconds { get; init; } = SegmentSec;
    /// <summary>Chunk time stamps are shifted by this many seconds while encoding (see <see cref="FfmpegArgs.EncodeSegments"/>).</summary>
    public const double TsOffset = 10;
    public const string AudioFile = "audio.m4a";
    const string JoinedVideo = "video.ts";

    /// <summary>
    /// The audio in one pass, the video in chunks, then a join without re-encoding. Not
    /// ConfigureAwait(false): <paramref name="parts"/> is changed on the caller's thread, which saves it. If the joined
    /// copy doesn't hold exactly the original's frames, it compresses the whole file again in one piece instead.
    /// </summary>
    public async Task<EncodeResult> EncodeAsync(Job job, Quality q, VideoEncoder encoder, string output, ResumeState parts,
        Action partsChanged, IProgress<StageProgress>? progress, CancellationToken ct, Func<bool>? finishChunkOnStop = null)
    {
        var p = job.Probe!;
        var dir = parts.WorkDir;
        if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); ResumeState.HideFolder(dir); }
        var priority = lowPriority() ? RunPriority.BelowNormal : RunPriority.Normal;
        Log.Write($"  encode {q.DisplayName()} on the {encoder.DisplayName()} in chunks" +
                  (parts.DoneSeconds > 0 ? $", resuming at {parts.DoneSeconds:0.###} s ({parts.Segments.Count} chunks done)" : ""));

        // 1. Audio, once.
        var audioPath = Path.Combine(dir, AudioFile);
        var plan = job.KeptPlan;
        bool hasAudio = plan.Audio.Count > 0;
        if (hasAudio && !parts.AudioDone)
        {
            TryDelete(audioPath);
            var args = FfmpegArgs.EncodeAudio(job.SourcePath, plan, audioPath);
            var r = await ProcessRunner.RunAsync(tools.Ffmpeg, args, priority, null, null, ct);
            if (r.ExitCode != 0 || !File.Exists(audioPath)) return Failed("audio", args, r);
            parts.AudioDone = true;
            partsChanged();
        }

        // 2. Video chunks, from the end of the last finished one.
        if (!parts.VideoDone)
        {
            var known = parts.Segments.Select(x => x.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(dir, "seg*.ts"))
                if (!known.Contains(Path.GetFileName(f))) TryDelete(f); // half-written when the last run stopped
            int first = parts.Segments.Count;
            double resumeAt = parts.DoneSeconds;
            var list = Path.Combine(dir, $"list{first}.csv");
            TryDelete(list);
            var args = FfmpegArgs.EncodeSegments(job.SourcePath, p, q, encoder, dir, first, resumeAt, list, SegmentSeconds, TsOffset);
            Log.Write($"  ffmpeg {Log.Args(args)}");
            // On a pause ffmpeg gets time to finish the frames in flight and close its chunk, which is then kept.
            // Large videos need several seconds for that (9 s measured for 1080x1920 at 60 fps); cancel stops at once.
            var run = ProcessRunner.RunAsync(tools.Ffmpeg, args, priority,
                line => ReportFrom(line, resumeAt, p.DurationSec, progress), null, ct,
                stopGrace: () => finishChunkOnStop?.Invoke() == true ? PauseGrace : TimeSpan.FromSeconds(2));
            // Record each chunk as ffmpeg finishes it, so a crash or power cut loses at most the chunk being written.
            while (!run.IsCompleted)
            {
                await Task.WhenAny(run, Task.Delay(1000, CancellationToken.None));
                await RecordFinishedAsync(parts, list, partsChanged);
            }
            ProcessResult result;
            try { result = await run; }
            finally { await RecordFinishedAsync(parts, list, partsChanged); } // also when paused: ffmpeg closes its chunk on the way out
            if (result.ExitCode != 0) return Failed("video", args, result);
            parts.VideoDone = true;
            partsChanged();
        }

        // 3. Join: the chunks end to end (MPEG-TS joins byte by byte), then into the MP4 with the audio.
        var joined = Path.Combine(dir, JoinedVideo);
        TryDelete(joined);
        await using (var outStream = File.Create(joined))
            foreach (var seg in parts.Segments)
                await using (var inStream = File.OpenRead(Path.Combine(dir, seg.File)))
                    await inStream.CopyToAsync(outStream, ct);
        var joinArgs = FfmpegArgs.JoinSegments(joined, hasAudio ? audioPath : null, job.SourcePath, q, encoder, output, appVersion, TsOffset, plan);
        var jr = await ProcessRunner.RunAsync(tools.Ffmpeg, joinArgs, priority, null, null, ct);
        TryDelete(joined);
        if (jr.ExitCode != 0 || !File.Exists(output)) return Failed("join", joinArgs, jr);
        progress?.Report(new StageProgress(Stage.Encoding, 1, 0));

        // 4. Every frame exactly once, or start again in one piece (a safeguard for uneven frame timing).
        long? want = await CountFramesAsync(job.SourcePath, ct), got = await CountFramesAsync(output, ct);
        if (want is null || got != want)
        {
            Log.Write($"  joined copy has {got?.ToString() ?? "?"} frames, the original {want?.ToString() ?? "?"}: compressing in one piece instead");
            TryDelete(output);
            return await EncodeWholeAsync(job, q, encoder, output, progress, ct);
        }
        return new EncodeResult(true, new FileInfo(output).Length, null);
    }

    /// <summary>Adds the chunks ffmpeg has finished (listed in its csv) to <paramref name="parts"/>.</summary>
    async Task RecordFinishedAsync(ResumeState parts, string list, Action partsChanged)
    {
        var lines = new List<string>();
        try
        {
            if (!File.Exists(list)) return;
            // ffmpeg keeps the list open for writing while it runs, so it must be opened sharing write access
            // (File.ReadAllLines refuses, and chunks would only be recorded once ffmpeg exits: none after a crash).
            using var reader = new StreamReader(new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (await reader.ReadLineAsync() is { } l) lines.Add(l);
        }
        catch (IOException) { return; } // next time
        // A line ffmpeg is still writing has no end time yet (name,start,end): leave it for next time.
        if (lines.Count > 0 && lines[^1].Split(',').Length < 3) lines.RemoveAt(lines.Count - 1);
        foreach (var line in lines)
        {
            var name = line.Split(',')[0].Trim();
            if (name.Length == 0 || parts.Segments.Any(x => string.Equals(x.File, name, StringComparison.OrdinalIgnoreCase))) continue;
            var path = Path.Combine(parts.WorkDir, name);
            if (await LastFrameTimeAsync(path) is not double last) break; // can't read it: not counted, it'll be redone
            // The next chunk starts just after this chunk's last frame (1 ms: far less than any frame gap, far more than rounding).
            parts.Segments.Add(new DoneSegment(name, new FileInfo(path).Length, Math.Round(last - TsOffset + 0.001, 6)));
            partsChanged(); // after each one: reading a chunk can be slow, and a pause or crash shouldn't wait for the rest
        }
    }

    async Task<double?> LastFrameTimeAsync(string chunk)
    {
        double? max = null;
        var r = await ProcessRunner.RunAsync(tools.Ffprobe, FfmpegArgs.FrameTimes(chunk), RunPriority.BelowNormal, line =>
        {
            if (double.TryParse(line.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                lock (this) max = max is double m ? Math.Max(m, t) : t;
        }, null, CancellationToken.None);
        return r.ExitCode == 0 ? max : null;
    }

    async Task<long?> CountFramesAsync(string path, CancellationToken ct)
    {
        string? first = null;
        var r = await ProcessRunner.RunAsync(tools.Ffprobe, FfmpegArgs.CountFrames(path), RunPriority.BelowNormal, l => first ??= l, null, ct);
        return r.ExitCode == 0 && long.TryParse(first?.Trim().TrimEnd(','), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    static EncodeResult Failed(string step, List<string> args, ProcessResult r)
    {
        Log.Write($"  {step} step failed: ffmpeg {Log.Args(args)}\n  ffmpeg stderr:\n" + string.Join('\n', r.StderrTail));
        return new EncodeResult(false, 0, r.LastError);
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Progress of a chunk run: ffmpeg counts from where this run started.</summary>
    static void ReportFrom(string line, double resumeAt, double duration, IProgress<StageProgress>? progress)
    {
        if (progress is null || duration <= 0) return;
        if (FfmpegArgs.ParseProgressSeconds(line) is double s)
            progress.Report(new StageProgress(Stage.Encoding, Math.Clamp((resumeAt + s) / duration, 0, 1), Math.Min(s, duration)));
    }

    /// <summary>The whole file in one ffmpeg run (not resumable): the fallback when chunks don't join exactly.</summary>
    async Task<EncodeResult> EncodeWholeAsync(Job job, Quality q, VideoEncoder encoder, string output, IProgress<StageProgress>? progress, CancellationToken ct)
    {
        var p = job.Probe!;
        var args = FfmpegArgs.Encode(job.SourcePath, p, q, output, appVersion, encoder: encoder, plan: job.KeptPlan);
        Log.Write($"  encode {q.DisplayName()} on the {encoder.DisplayName()} in one piece: ffmpeg {Log.Args(args)}");
        var r = await ProcessRunner.RunAsync(tools.Ffmpeg, args, lowPriority() ? RunPriority.BelowNormal : RunPriority.Normal,
            line => Report(line, p.DurationSec, Stage.Encoding, progress), null, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || !File.Exists(output))
        {
            Log.Write("  ffmpeg stderr:\n" + string.Join('\n', r.StderrTail));
            return new EncodeResult(false, 0, r.LastError);
        }
        return new EncodeResult(true, new FileInfo(output).Length, null);
    }

    public async Task<VerifyResult> VerifyAsync(Job job, string output, IProgress<StageProgress>? progress, CancellationToken ct)
    {
        var src = job.Probe!;
        var outProbe = await ProbeAsync(output, ct).ConfigureAwait(false);
        if (outProbe.Info is not ProbeInfo o) return new VerifyResult(false, null, "The copy couldn't be read back, so it wasn't saved.");
        Log.Write($"  copy: {o.Width}x{o.Height}, {o.AvgFps:0.###} fps, {o.DurationSec:0.###} s");
        if (o.Width != src.Width || o.Height != src.Height)
            return new VerifyResult(false, null, $"The copy's picture size ({o.Width}×{o.Height}) didn't match the original ({src.Width}×{src.Height}), so it wasn't saved.");
        if (src.AvgFps > 0 && Math.Abs(o.AvgFps - src.AvgFps) / src.AvgFps > 0.005)
            return new VerifyResult(false, null, "The copy's frame rate didn't match the original, so it wasn't saved.");
        if (Math.Abs(o.DurationSec - src.DurationSec) > 0.5)
            return new VerifyResult(false, null, "The copy's length didn't match the original, so it wasn't saved.");

        var args = FfmpegArgs.Ssim(output, job.SourcePath, src.VideoStreamIndex);
        var r = await ProcessRunner.RunAsync(tools.Ffmpeg, args, lowPriority() ? RunPriority.BelowNormal : RunPriority.Normal,
            line => Report(line, src.DurationSec, Stage.Checking, progress), null, ct, tailLines: 200).ConfigureAwait(false);
        var ssim = FfmpegArgs.ParseSsim(r.StderrTail);
        Log.Write($"  SSIM: {(ssim is double s ? s.ToString("0.0000", CultureInfo.InvariantCulture) : "not measured")}");
        if (r.ExitCode != 0 || ssim is null)
        {
            Log.Write("  ffmpeg stderr:\n" + string.Join('\n', r.StderrTail.TakeLast(50)));
            return new VerifyResult(false, null, $"The quality check couldn't run ({r.LastError}), so the copy wasn't saved.");
        }
        if (ssim < MinSsim)
            return new VerifyResult(false, ssim, string.Format(CultureInfo.InvariantCulture,
                "The compressed copy didn't look close enough to the original (score {0:0.000}, needs {1:0.000}), so it wasn't saved.", ssim, MinSsim));
        return new VerifyResult(true, ssim, null);
    }

    /// <summary>Files shorter than this get one sample from the middle instead of three.</summary>
    public const double ShortFileSec = 30;

    /// <summary>Seconds of video in each sample.</summary>
    public const double SampleSec = 2;

    /// <summary>Where the samples start: one in the middle of a short file, else at 20%, 50% and 80%.</summary>
    public static double[] SampleStarts(double durationSec) => durationSec < ShortFileSec
        ? [Math.Max(0, durationSec / 2 - SampleSec / 2)]
        : [durationSec * 0.2, durationSec * 0.5, durationSec * 0.8];

    /// <summary>2-second samples, each encoded at CRF 17 and 20 in one ffmpeg run.
    /// <paramref name="busy"/> is asked before each sample: while another file is encoding, the sample runs on one
    /// thread at idle priority so it doesn't slow that encode; otherwise it uses all cores at below-normal priority.</summary>
    /// <param name="progress">Share done as frames are encoded, and after each sample but the last, the estimate
    /// from the samples so far.</param>
    public async Task<SizeEstimate?> EstimateAsync(string path, ProbeInfo probe, VideoEncoder encoder, Func<bool> busy,
        IProgress<EstimateProgress>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(AppPaths.Temp, "est-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            int frames = probe.AvgFps > 0 ? Math.Max(1, (int)Math.Round(probe.AvgFps * SampleSec)) : 60;
            var starts = SampleStarts(probe.DurationSec);
            long copyBytes = 0, b17 = 0, b20 = 0;
            SizeEstimate? partial = null;
            for (int i = 0; i < starts.Length; i++)
            {
                string copy = Path.Combine(dir, $"src{i}.mkv"), e17 = Path.Combine(dir, $"enc{i}-17.mkv"), e20 = Path.Combine(dir, $"enc{i}-20.mkv");
                bool isBusy = busy();
                var args = FfmpegArgs.Sample(path, probe.VideoStreamIndex, starts[i], frames, copy, e17, e20, singleThread: isBusy, encoder);
                int done = i;
                var soFar = partial;
                void OnLine(string line)
                {
                    if (FfmpegArgs.ParseProgressFrame(line) is int f)
                        progress?.Report(new EstimateProgress((done + Math.Min(1.0, f / (double)frames)) / starts.Length, soFar));
                }
                if (!await Run(args, isBusy ? RunPriority.Idle : RunPriority.BelowNormal, OnLine, ct).ConfigureAwait(false)) return null;
                if (!File.Exists(copy) || !File.Exists(e17) || !File.Exists(e20)) return null;
                copyBytes += new FileInfo(copy).Length;
                b17 += new FileInfo(e17).Length;
                b20 += new FileInfo(e20).Length;
                if (i < starts.Length - 1 && copyBytes > 0 && b17 > 0 && b20 > 0)
                {
                    partial = SizeMath.Build(probe, b17 / (double)copyBytes, b20 / (double)copyBytes, DateTime.UtcNow, encoder);
                    progress?.Report(new EstimateProgress((i + 1) / (double)starts.Length, partial));
                }
            }
            if (copyBytes <= 0 || b17 <= 0 || b20 <= 0) return null;
            return SizeMath.Build(probe, b17 / (double)copyBytes, b20 / (double)copyBytes, DateTime.UtcNow, encoder);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    async Task<bool> Run(List<string> args, RunPriority priority, Action<string>? onStdout, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(tools.Ffmpeg, args, priority, onStdout, null, ct, tailLines: 10).ConfigureAwait(false);
        if (r.ExitCode != 0) Log.Write($"  estimate step failed: {r.LastError}");
        return r.ExitCode == 0;
    }

    static void Report(string line, double duration, Stage stage, IProgress<StageProgress>? progress)
    {
        if (progress is null || duration <= 0) return;
        if (FfmpegArgs.ParseProgressSeconds(line) is double s)
            progress.Report(new StageProgress(stage, Math.Clamp(s / duration, 0, 1), Math.Min(s, duration)));
        else if (line == "progress=end")
            progress.Report(new StageProgress(stage, 1, duration));
    }

    /// <summary>True when a short test encode on the graphics chip (Intel Quick Sync) works on this computer.</summary>
    public async Task<bool> QuickSyncWorksAsync(CancellationToken ct)
    {
        try
        {
            var r = await ProcessRunner.RunAsync(tools.Ffmpeg, FfmpegArgs.QuickSyncTest(), RunPriority.BelowNormal, null, null, ct,
                tailLines: 5).ConfigureAwait(false);
            if (r.ExitCode != 0) Log.Write($"Graphics chip (Quick Sync) not available: {r.LastError}");
            return r.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"Graphics chip test failed: {e.Message}");
            return false;
        }
    }

    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        string? first = null;
        await ProcessRunner.RunAsync(tools.Ffmpeg, ["-hide_banner", "-version"], RunPriority.Normal,
            l => first ??= l, null, ct).ConfigureAwait(false);
        return first;
    }
}
