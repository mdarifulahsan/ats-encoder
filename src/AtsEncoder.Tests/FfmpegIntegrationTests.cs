using System.Security.Cryptography;
using AtsEncoder.Core;

namespace AtsEncoder.Tests;

/// <summary>
/// Runs the real bundled ffmpeg on generated media. Needs tools\ffmpeg in the repository;
/// without it these tests pass without doing anything.
/// </summary>
public sealed class FfmpegFixture : IDisposable
{
    public Tools? Tools { get; }
    public string Dir { get; } = Directory.CreateTempSubdirectory("ats-media-").FullName;

    public FfmpegFixture()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "tools", "ffmpeg");
            if (File.Exists(Path.Combine(f, "ffmpeg.exe")) && File.Exists(Path.Combine(f, "ffprobe.exe")))
            {
                Tools = new Tools { Ffmpeg = Path.Combine(f, "ffmpeg.exe"), Ffprobe = Path.Combine(f, "ffprobe.exe") };
                break;
            }
        }
    }

    /// <summary>Generates a test file with ffmpeg (writing only to the test folder).</summary>
    public async Task<string> Make(string name, params string[] args)
    {
        var path = Path.Combine(Dir, name);
        if (File.Exists(path)) return path;
        var r = await ProcessRunner.RunAsync(Tools!.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", .. args, path],
            RunPriority.Normal, null, null, default);
        Assert.True(r.ExitCode == 0, r.LastError);
        return path;
    }

    // A high-quality source, so a CRF 17 to 20 copy is smaller.
    static readonly string[] Hq = ["-c:v", "libx264", "-preset", "ultrafast", "-crf", "6", "-pix_fmt", "yuv420p"];

    public Task<string> Plain(string name = "plain.mp4", int seconds = 4, string size = "640x360") =>
        Make(name, ["-f", "lavfi", "-i", $"testsrc2=size={size}:rate=30:duration={seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
            .. Hq, "-c:a", "aac", "-b:a", "192k", "-shortest"]);

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

public sealed class FfmpegIntegrationTests(FfmpegFixture fx) : IClassFixture<FfmpegFixture>
{
    FfmpegEngine Engine => new(fx.Tools!, "1.0.0", () => true);

    static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    static async Task<Job> Probed(FfmpegEngine engine, string path, Quality q = Quality.Maximum)
    {
        var fi = new FileInfo(path);
        var job = new Job { SourcePath = path, SourceBytes = fi.Length, SourceModifiedUtc = fi.LastWriteTimeUtc, Quality = q };
        var r = await engine.ProbeAsync(path, default);
        Assert.True(r.Supported, r.Refusal);
        job.Probe = r.Info;
        return job;
    }

    [Fact]
    public async Task CompressesBanglaNameWithSpacesEndToEnd()
    {
        if (fx.Tools is null) return;
        var src = await fx.Plain("ছুটির দিন clip.mp4");
        var before = Hash(src);
        var engine = Engine;
        var job = await Probed(engine, src, Quality.High);
        var outDir = Path.Combine(fx.Dir, "out1");
        await new JobRunner(engine).RunAsync(job, outDir, null, default);

        Assert.True(job.Status == JobStatus.Done, job.Message);
        Assert.Equal(Path.Combine(outDir, "ছুটির দিন clip - ats-high.mp4"), job.OutputPath);
        Assert.True(job.Ssim >= 0.98);
        Assert.Equal(before, Hash(src)); // original unchanged
        Assert.Empty(Directory.GetFiles(outDir, "*.part.mp4"));

        var outProbe = await engine.ProbeAsync(job.OutputPath!, default);
        Assert.Equal("ATS Encoder 1.0.0; quality=high", outProbe.Info!.AtsTag);
        Assert.Equal(640, outProbe.Info.Width);
        Assert.Single(outProbe.Info.Audio);
    }

    async Task<long> Frames(string path)
    {
        string? n = null;
        await ProcessRunner.RunAsync(fx.Tools!.Ffprobe, FfmpegArgs.CountFrames(path), RunPriority.Normal, l => n ??= l, null, default);
        return long.Parse(n!.Trim().TrimEnd(','));
    }

    async Task<double> StartTime(string path, string stream)
    {
        string? t = null;
        await ProcessRunner.RunAsync(fx.Tools!.Ffprobe, ["-v", "error", "-select_streams", stream, "-show_entries", "stream=start_time", "-of", "csv=p=0", path],
            RunPriority.Normal, l => t ??= l, null, default);
        return double.Parse(t!.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Compresses in 2-second chunks, pauses once <paramref name="pauseAfter"/> chunks are done, then continues.</summary>
    async Task<(Job Job, int ChunksAtPause)> PauseAndResume(string src, string outName, VideoEncoder encoder, int pauseAfter = 2)
    {
        var engine = new FfmpegEngine(fx.Tools!, "1.0.0", () => true) { SegmentSeconds = 2 };
        var job = await Probed(engine, src, Quality.High);
        var outDir = Path.Combine(fx.Dir, outName);
        using var cts = new CancellationTokenSource();
        job.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Job.Resume) && job.Resume?.Segments.Count >= pauseAfter) cts.Cancel(); };
        await new JobRunner(engine) { Encoder = () => encoder, Pausing = () => true }.RunAsync(job, outDir, null, cts.Token);
        Assert.Equal(JobStatus.Paused, job.Status);
        int atPause = job.Resume!.Segments.Count;
        Assert.True(atPause >= pauseAfter);
        int total = (int)Math.Ceiling(job.Probe!.DurationSec / 2 - 0.01);
        Assert.True(atPause < total, $"paused only after all {total} chunks: chunks weren't recorded while ffmpeg ran");
        Assert.True(job.Resume.DoneSeconds > 0);

        await new JobRunner(engine) { Encoder = () => encoder }.RunAsync(job, outDir, null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
        Assert.Null(job.Resume);
        Assert.Empty(Directory.GetDirectories(outDir)); // chunk folder gone
        return (job, atPause);
    }

    [Fact]
    public async Task PausedAndResumedCopyHasEveryFrameAndKeepsSync()
    {
        if (fx.Tools is null) return;
        var src = await fx.Plain("resume plain.mp4", seconds: 30, size: "1280x720");
        var before = Hash(src);
        var (job, _) = await PauseAndResume(src, "out-resume", VideoEncoder.Processor);
        Assert.Equal(await Frames(src), await Frames(job.OutputPath!));
        Assert.True(job.Ssim >= FfmpegEngine.MinSsim);
        Assert.Equal(before, Hash(src));
        var o = await Engine.ProbeAsync(job.OutputPath!, default);
        Assert.Equal("ATS Encoder 1.0.0; quality=high", o.Info!.AtsTag);
        Assert.Single(o.Info.Audio);
        Assert.Equal(30, o.Info.DurationSec, 1);
    }

    [Fact]
    public async Task UnevenFrameTimingAndLateAudioSurviveAPause()
    {
        if (fx.Tools is null) return;
        // Two frames in every seven missing (uneven frame timing, like many phone videos) and audio starting 0.5 s late.
        var src = await fx.Make("resume vfr.mp4", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=60:duration=30",
            "-itsoffset", "0.5", "-f", "lavfi", "-i", "sine=frequency=440:duration=29.5",
            "-vf", "select='not(between(mod(n\\,7)\\,2\\,3))'", "-fps_mode", "vfr",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "6", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k");
        var (job, _) = await PauseAndResume(src, "out-resume-vfr", VideoEncoder.Processor);
        Assert.Equal(await Frames(src), await Frames(job.OutputPath!));
        double srcOffset = await StartTime(src, "a:0") - await StartTime(src, "v:0");
        double outOffset = await StartTime(job.OutputPath!, "a:0") - await StartTime(job.OutputPath!, "v:0");
        Assert.True(Math.Abs(srcOffset - outOffset) < 0.03, $"audio offset {srcOffset:0.000} s became {outOffset:0.000} s"); // AAC start-up delay is 21 ms
        Assert.True(job.Ssim >= FfmpegEngine.MinSsim);
    }

    [Fact]
    public async Task GraphicsChipPausedAndResumedHasEveryFrame()
    {
        if (fx.Tools is null || !await Engine.QuickSyncWorksAsync(default)) return;
        var src = await fx.Plain("resume chip.mp4", seconds: 30, size: "1920x1080");
        var (job, _) = await PauseAndResume(src, "out-resume-chip", VideoEncoder.QuickSync);
        Assert.Equal(VideoEncoder.QuickSync, job.UsedEncoder);
        Assert.Equal(await Frames(src), await Frames(job.OutputPath!));
    }

    [Fact]
    public async Task GraphicsChipCompressesAndPassesTheCheck()
    {
        // Real Quick Sync: runs only on a computer with an Intel graphics chip.
        if (fx.Tools is null || !await Engine.QuickSyncWorksAsync(default)) return;
        var src = await fx.Plain("chip source.mp4", seconds: 4, size: "1280x720");
        var before = Hash(src);
        var engine = Engine;
        var job = await Probed(engine, src, Quality.Balanced);
        var outDir = Path.Combine(fx.Dir, "out-chip");
        await new JobRunner(engine) { Encoder = () => VideoEncoder.QuickSync }.RunAsync(job, outDir, null, default);

        Assert.True(job.Status == JobStatus.Done, job.Message);
        Assert.Equal(VideoEncoder.QuickSync, job.UsedEncoder);
        Assert.True(job.Ssim >= FfmpegEngine.MinSsim);
        Assert.True(job.OutputBytes < job.SourceBytes);
        Assert.Equal(before, Hash(src));
        var outProbe = await engine.ProbeAsync(job.OutputPath!, default);
        Assert.Equal("ATS Encoder 1.0.0; quality=balanced; encoder=qsv", outProbe.Info!.AtsTag);
        Assert.Equal("h264", outProbe.Info.VideoCodec);
        Assert.Equal(1280, outProbe.Info.Width);
        Assert.Single(outProbe.Info.Audio);
    }

    [Fact]
    public async Task GraphicsChipEstimateIsMarkedForTheChip()
    {
        if (fx.Tools is null || !await Engine.QuickSyncWorksAsync(default)) return;
        var src = await fx.Plain("chip estimate.mp4", seconds: 4, size: "1280x720");
        var job = await Probed(Engine, src);
        var e = await Engine.EstimateAsync(src, job.Probe!, VideoEncoder.QuickSync, () => false, null, default);
        Assert.NotNull(e);
        Assert.Equal(VideoEncoder.QuickSync, e.Encoder);
        Assert.True(e.Bytes[Quality.Maximum] >= e.Bytes[Quality.Smallest]);
    }

    [Fact]
    public async Task RotatedVideoKeepsDisplayedSize()
    {
        if (fx.Tools is null) return;
        var plain = await fx.Plain();
        var src = await fx.Make("rotated.mp4", "-display_rotation", "90", "-i", plain, "-c", "copy");
        var engine = Engine;
        var job = await Probed(engine, src);
        Assert.Equal(360, job.Probe!.Width);
        Assert.Equal(640, job.Probe.Height);
        await new JobRunner(engine).RunAsync(job, Path.Combine(fx.Dir, "out2"), null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
        var o = (await engine.ProbeAsync(job.OutputPath!, default)).Info!;
        Assert.Equal((360, 640, 0), (o.Width, o.Height, o.Rotation));
    }

    [Fact]
    public async Task NoAudioWorks()
    {
        if (fx.Tools is null) return;
        var src = await fx.Make("noaudio.mkv", ["-f", "lavfi", "-i", "testsrc2=size=320x240:rate=24:duration=3", "-c:v", "libx264", "-crf", "6", "-pix_fmt", "yuv420p"]);
        var engine = Engine;
        var job = await Probed(engine, src);
        Assert.Empty(job.Probe!.Audio);
        await new JobRunner(engine).RunAsync(job, Path.Combine(fx.Dir, "out3"), null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
    }

    [Fact]
    public async Task RefusesTenBitHdrAndDamaged()
    {
        if (fx.Tools is null) return;
        var tenBit = await fx.Make("tenbit.mp4", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=1", "-c:v", "libx264", "-pix_fmt", "yuv420p10le");
        var hdr = await fx.Make("hdr.mp4", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=1", "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-bsf:v", "h264_metadata=colour_primaries=9:transfer_characteristics=16:matrix_coefficients=9"); // BT.2020 + PQ
        var plain = await fx.Plain();
        var damaged = Path.Combine(fx.Dir, "damaged.mp4");
        var bytes = File.ReadAllBytes(plain);
        File.WriteAllBytes(damaged, bytes[..(bytes.Length / 50)]);
        var junk = Path.Combine(fx.Dir, "junk.mp4");
        File.WriteAllText(junk, "this is not a video");

        Assert.Equal(ProbeParser.MsgTenBit, (await Engine.ProbeAsync(tenBit, default)).Refusal);
        Assert.Equal(ProbeParser.MsgHdr, (await Engine.ProbeAsync(hdr, default)).Refusal);
        Assert.Equal(ProbeParser.MsgUnreadable, (await Engine.ProbeAsync(junk, default)).Refusal);
        // A truncated MP4 loses its index and can't be read.
        Assert.False((await Engine.ProbeAsync(damaged, default)).Supported);
    }

    [Fact]
    public async Task MultiTrackMkvKeepsMainAudioOnly()
    {
        if (fx.Tools is null) return;
        var srt = Path.Combine(fx.Dir, "subs.srt");
        File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:02,000\nHello\n");
        var src = await fx.Make("multi.mkv", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=3",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-f", "lavfi", "-i", "sine=frequency=880:duration=3", "-i", srt,
            "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-crf", "6", "-pix_fmt", "yuv420p", "-c:a", "aac", "-c:s", "srt",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=ben", "-disposition:a:0", "0", "-disposition:a:1", "default");
        var engine = Engine;
        var job = await Probed(engine, src);
        Assert.Equal(2, job.Probe!.Audio.Count);
        Assert.Equal("ben", job.Probe.MainAudio!.Language);
        await new JobRunner(engine).RunAsync(job, Path.Combine(fx.Dir, "out4"), null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
        var o = (await engine.ProbeAsync(job.OutputPath!, default)).Info!;
        Assert.Single(o.Audio);
        Assert.Equal("ben", o.Audio[0].Language);
        Assert.Empty(o.Subtitles);
    }

    [Fact]
    public async Task AllTracksAndTextSubtitlesSurviveChunksAndAPause()
    {
        if (fx.Tools is null) return;
        var srt = Path.Combine(fx.Dir, "subs2.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n\n2\n00:00:04,000 --> 00:00:05,000\nবিদায়\n");
        var src = await fx.Make("multi2.mkv", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6", "-f", "lavfi", "-i", "sine=frequency=880:duration=6", "-i", srt,
            "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-crf", "6", "-pix_fmt", "yuv420p", "-c:a", "aac", "-c:s", "srt",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=ben", "-metadata:s:a:1", "title=Bangla dub",
            "-disposition:a:0", "default", "-disposition:a:1", "0", "-metadata:s:s:0", "language=ben");
        var engine = new FfmpegEngine(fx.Tools!, "2.0.0", () => true) { SegmentSeconds = 2 };
        var job = await Probed(engine, src, Quality.High);
        var outDir = Path.Combine(fx.Dir, "out-tracks");
        // Both audio tracks, the subtitle, and the second (Bangla) track playing first.
        TrackChoice Choose(Job j) => new([.. j.Probe!.Audio.Select(a => a.Index)], j.Probe.Audio[1].Index, [j.Probe.Subtitles[0].Index]);
        using (var cts = new CancellationTokenSource())
        {
            System.ComponentModel.PropertyChangedEventHandler h = (_, e) =>
            {
                if (e.PropertyName == nameof(Job.Resume) && job.Resume?.Segments.Count >= 1 && !cts.IsCancellationRequested) cts.Cancel();
            };
            job.PropertyChanged += h;
            try { await new JobRunner(engine) { Pausing = () => true, ResolveTracks = Choose }.RunAsync(job, outDir, null, cts.Token); }
            finally { job.PropertyChanged -= h; }
        }
        Assert.Equal(JobStatus.Paused, job.Status);
        Assert.True(job.Resume!.AudioDone);
        await new JobRunner(engine) { ResolveTracks = Choose }.RunAsync(job, outDir, null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);

        var o = (await engine.ProbeAsync(job.OutputPath!, default)).Info!;
        Assert.Equal(["eng", "ben"], o.Audio.Select(a => a.Language));
        Assert.Equal("Bangla dub", o.Audio[1].Title);
        Assert.Equal([false, true], o.Audio.Select(a => a.IsDefault));
        var sub = Assert.Single(o.Subtitles);
        Assert.Equal("mov_text", sub.Codec);
        Assert.Equal("ben", sub.Language);
        Assert.Equal(await Frames(src), await Frames(job.OutputPath!));
    }

    [Fact]
    public async Task ChangedTracksStartAPausedFileAgain()
    {
        if (fx.Tools is null) return;
        var src = await fx.Make("multi3.mkv", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=3",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=3", "-f", "lavfi", "-i", "sine=frequency=880:duration=3",
            "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-crf", "6", "-pix_fmt", "yuv420p", "-c:a", "aac");
        var engine = new FfmpegEngine(fx.Tools!, "2.0.0", () => true) { SegmentSeconds = 1 };
        var job = await Probed(engine, src, Quality.High);
        var outDir = Path.Combine(fx.Dir, "out-tracks2");
        using (var cts = new CancellationTokenSource())
        {
            System.ComponentModel.PropertyChangedEventHandler h = (_, e) =>
            {
                if (e.PropertyName == nameof(Job.Resume) && job.Resume?.Segments.Count >= 1 && !cts.IsCancellationRequested) cts.Cancel();
            };
            job.PropertyChanged += h;
            try { await new JobRunner(engine) { Pausing = () => true }.RunAsync(job, outDir, null, cts.Token); }
            finally { job.PropertyChanged -= h; }
        }
        Assert.Equal(JobStatus.Paused, job.Status);
        var oldDir = job.Resume!.WorkDir;
        job.Tracks = new TrackChoice([.. job.Probe!.Audio.Select(a => a.Index)], null, []);
        await new JobRunner(engine) { ResolveTracks = j => j.Tracks! }.RunAsync(job, outDir, null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
        Assert.Equal(2, (await engine.ProbeAsync(job.OutputPath!, default)).Info!.Audio.Count);
        Assert.False(Directory.Exists(oldDir));
    }

    /// <summary>SSIM of two pictures, with ffmpeg.</summary>
    async Task<double> PictureSsim(byte[] a, byte[] b)
    {
        string pa = Path.Combine(fx.Dir, Guid.NewGuid().ToString("N") + ".png"), pb = Path.Combine(fx.Dir, Guid.NewGuid().ToString("N") + ".png");
        await File.WriteAllBytesAsync(pa, a);
        await File.WriteAllBytesAsync(pb, b);
        var r = await ProcessRunner.RunAsync(fx.Tools!.Ffmpeg, ["-hide_banner", "-i", pa, "-i", pb, "-lavfi", "ssim", "-f", "null", "-"],
            RunPriority.Normal, null, null, default, tailLines: 50);
        return FfmpegArgs.ParseSsim(r.StderrTail)!.Value;
    }

    static (int W, int H) PngSize(byte[] png) =>
        (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

    [Theory]
    [InlineData(0)]
    [InlineData(3)] // the video starts 3 s into the file's timeline
    public async Task ExactFramesMatchTheSameMomentInOriginalAndCopy(int startOffset)
    {
        if (fx.Tools is null) return;
        var src = await fx.Make($"moving{startOffset}.mp4", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=4",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "6", "-pix_fmt", "yuv420p", "-output_ts_offset", startOffset.ToString());
        var engine = new FfmpegEngine(fx.Tools!, "2.0.0", () => true) { SegmentSeconds = 2 };
        var job = await Probed(engine, src, Quality.High);
        Assert.Equal(startOffset, job.Probe!.VideoStartSec, 1);
        await new JobRunner(engine).RunAsync(job, Path.Combine(fx.Dir, $"out-frames{startOffset}"), null, default);
        Assert.True(job.Status == JobStatus.Done, job.Message);
        var copy = (await engine.ProbeAsync(job.OutputPath!, default)).Info!;

        var orig1 = (await engine.ExactFrameAsync(src, job.Probe, 1.5, default))!;
        var copy1 = (await engine.ExactFrameAsync(job.OutputPath!, copy, 1.5, default))!;
        var copyLater = (await engine.ExactFrameAsync(job.OutputPath!, copy, 1.5 + 1 / 30.0, default))!;
        Assert.Equal((640, 360), PngSize(orig1)); // full size
        double same = await PictureSsim(orig1, copy1), offByOne = await PictureSsim(orig1, copyLater);
        Assert.True(same > 0.97, $"same moment: {same}");
        Assert.True(same > offByOne + 0.02, $"same moment {same}, next frame {offByOne}");

        // Past the end gives the last frame rather than nothing.
        Assert.NotNull(await engine.ExactFrameAsync(src, job.Probe, 999, default));

        // Playing from 3 s: the last second, in real time, with both pictures at the same moment.
        Assert.Equal((640, 360), PairPlayback.Size(job.Probe));
        int half = 640 * 360 * 4;
        var moments = new List<double>();
        var pairs = new List<byte[]>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int frames = await engine.PlayPairAsync(src, job.Probe, job.OutputPath!, copy, 3, (t, px) => { moments.Add(t); pairs.Add([.. px]); return Task.CompletedTask; }, default);
        Assert.InRange(frames, 28, 31);
        Assert.True(clock.Elapsed.TotalSeconds > 0.9, $"played too fast: {clock.Elapsed}");
        Assert.Equal(3, moments[0], 3);
        double Difference(byte[] o, byte[] c) { long sum = 0; for (int i = 0; i < half; i++) sum += Math.Abs(o[i] - c[half + i]); return sum / (double)half; }
        for (int i = 0; i + 1 < pairs.Count; i += 5)
            Assert.True(Difference(pairs[i], pairs[i]) < Difference(pairs[i], pairs[i + 1]), $"pair {i} is not the same moment");

        // Stopping ends it at once.
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.PlayPairAsync(src, job.Probe, job.OutputPath!, copy, 0,
            (_, _) => { stop.Cancel(); return Task.CompletedTask; }, stop.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task EstimateGivesFallingSizes()
    {
        if (fx.Tools is null) return;
        var src = await fx.Plain("long.mp4", seconds: 12);
        var engine = Engine;
        var job = await Probed(engine, src);
        var e = await engine.EstimateAsync(src, job.Probe!, VideoEncoder.Processor, () => false, null, default);
        Assert.NotNull(e);
        Assert.True(e.Bytes[Quality.Maximum] > e.Bytes[Quality.High]);
        Assert.True(e.Bytes[Quality.Balanced] > e.Bytes[Quality.Smallest]);
        Assert.True(e.Bytes[Quality.Maximum] < job.SourceBytes);
    }

    [Fact]
    public async Task EstimateWorksWhenBusyAndForThreeSamples()
    {
        if (fx.Tools is null) return;
        var src = await fx.Plain("long40.mp4", seconds: 40, size: "320x240");
        var engine = Engine;
        var job = await Probed(engine, src);
        Assert.Equal(3, FfmpegEngine.SampleStarts(job.Probe!.DurationSec).Length);
        var reports = new List<EstimateProgress>();
        var progress = new SyncProgress<EstimateProgress>(reports.Add);
        var e = await engine.EstimateAsync(src, job.Probe!, VideoEncoder.Processor, () => true, progress, default);
        Assert.NotNull(e);
        Assert.True(e.Bytes[Quality.Maximum] > e.Bytes[Quality.Smallest]);
        lock (reports)
        {
            Assert.NotEmpty(reports);
            Assert.All(reports, r => Assert.InRange(r.Fraction, 0, 1));
            // A provisional estimate after the first and after the second of three samples.
            Assert.Equal(2, reports.Where(r => r.Partial is not null).Select(r => r.Partial).Distinct().Count());
            Assert.Contains(reports, r => r.Partial is null && r.Fraction <= 1.0 / 3); // progress during the first sample
        }
    }

    /// <summary>Reports on the calling thread, so the test sees them in order.</summary>
    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { lock (this) report(value); }
    }

    /// <summary>The copied sample and both encodes must hold the same frames, or the ratios are off. Long GOP plus a
    /// seek point between keyframes is the case where a time limit used to let the copy run longer.</summary>
    [Fact]
    public async Task SampleOutputsHoldTheSameFrames()
    {
        if (fx.Tools is null) return;
        var src = await fx.Make("gop.mp4", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=8",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "6", "-g", "45", "-pix_fmt", "yuv420p");
        var dir = Directory.CreateDirectory(Path.Combine(fx.Dir, "sample")).FullName;
        string c = Path.Combine(dir, "c.mkv"), a = Path.Combine(dir, "a.mkv"), b = Path.Combine(dir, "b.mkv");
        var r = await ProcessRunner.RunAsync(fx.Tools.Ffmpeg, FfmpegArgs.Sample(src, 0, 3.3, 60, c, a, b, singleThread: false),
            RunPriority.Normal, null, null, default);
        Assert.True(r.ExitCode == 0, r.LastError);
        async Task<string> Frames(string f)
        {
            var o = new List<string>();
            await ProcessRunner.RunAsync(fx.Tools!.Ffprobe, ["-v", "error", "-count_packets", "-select_streams", "v:0",
                "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", f], RunPriority.Normal, o.Add, null, default);
            return string.Concat(o).Trim();
        }
        Assert.Equal("60", await Frames(c));
        Assert.Equal("60", await Frames(a));
        Assert.Equal("60", await Frames(b));
    }

    [Fact]
    public async Task CancelLeavesNoFilesAndNoProcess()
    {
        if (fx.Tools is null) return;
        var src = await fx.Plain("cancel.mp4", seconds: 60, size: "1280x720");
        var engine = Engine;
        var job = await Probed(engine, src);
        var outDir = Path.Combine(fx.Dir, "out5");
        using var cts = new CancellationTokenSource();
        var progress = new Progress<JobProgress>(p => { if (p.Fraction > 0.05) cts.Cancel(); });
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        await new JobRunner(engine).RunAsync(job, outDir, progress, cts.Token);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Empty(Directory.GetFiles(outDir));
        await Task.Delay(300);
        Assert.DoesNotContain(System.Diagnostics.Process.GetProcessesByName("ffmpeg"),
            p => { try { return p.MainModule?.FileName == fx.Tools.Ffmpeg; } catch { return false; } });
    }

    /// <summary>The preview still: a JPEG, upright for a phone video, fitted in the box, with no file left behind.</summary>
    [Fact]
    public async Task ThumbnailIsUprightJpegInsideBox()
    {
        if (fx.Tools is null) return;
        var plain = await fx.Plain("thumb-src.mp4", size: "1280x720");
        var rotated = await fx.Make("thumb-rotated.mp4", "-display_rotation", "90", "-i", plain, "-c", "copy");
        var leftovers = Directory.Exists(AppPaths.Temp) ? Directory.GetFiles(AppPaths.Temp, "thumb-*").Length : 0;

        var bytes = await Engine.ThumbnailAsync(rotated, 4, 320, default);

        Assert.NotNull(bytes);
        Assert.True(bytes.Length > 1000 && bytes[0] == 0xFF && bytes[1] == 0xD8, "not a JPEG");
        var jpg = Path.Combine(fx.Dir, "thumb.jpg");
        await File.WriteAllBytesAsync(jpg, bytes);
        var size = new System.Text.StringBuilder();
        await ProcessRunner.RunAsync(fx.Tools.Ffprobe, ["-v", "error", "-show_entries", "stream=width,height", "-of", "csv=p=0", jpg],
            RunPriority.Normal, l => size.Append(l.Trim()), null, default);
        Assert.Equal("180,320", size.ToString()); // 720x1280 upright, fitted in 320
        Assert.Equal(leftovers, Directory.GetFiles(AppPaths.Temp, "thumb-*").Length);
    }

    [Fact]
    public async Task ThumbnailOfUnreadableFileIsNull()
    {
        if (fx.Tools is null) return;
        var bad = Path.Combine(fx.Dir, "not-a-video.mp4");
        await File.WriteAllTextAsync(bad, "this is not a video");
        Assert.Null(await Engine.ThumbnailAsync(bad, 0, 320, default));
    }
}
