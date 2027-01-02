using AtsEncoder.Core;

namespace AtsEncoder.Tests;

public class ProbeParserTests
{
    static string Json(string streams, string format = """{ "duration": "10.0", "size": "1000000" }""") =>
        $$"""{ "streams": [ {{streams}} ], "format": {{format}} }""";

    const string Video = """{ "index": 0, "codec_type": "video", "codec_name": "h264", "width": 1920, "height": 1080, "avg_frame_rate": "30000/1001", "pix_fmt": "yuv420p", "bits_per_raw_sample": "8", "disposition": { "default": 1, "attached_pic": 0 } }""";

    [Fact]
    public void ReadsBasicVideo()
    {
        var r = ProbeParser.Parse(Json(Video));
        Assert.True(r.Supported);
        Assert.Equal(1920, r.Info!.Width);
        Assert.Equal(29.97, r.Info.AvgFps, 2);
        Assert.Equal(10.0, r.Info.DurationSec);
    }

    [Fact]
    public void RotationSwapsDisplayedSize()
    {
        var v = Video.Replace("\"disposition\"", "\"side_data_list\": [ { \"side_data_type\": \"Display Matrix\", \"rotation\": -90 } ], \"disposition\"");
        var r = ProbeParser.Parse(Json(v));
        Assert.Equal(1080, r.Info!.Width);
        Assert.Equal(1920, r.Info.Height);
        Assert.Equal(-90, r.Info.Rotation);
    }

    [Fact]
    public void OldRotateTagIsRead()
    {
        var v = Video.Replace("\"disposition\"", "\"tags\": { \"rotate\": \"90\" }, \"disposition\"");
        Assert.Equal(1080, ProbeParser.Parse(Json(v)).Info!.Width);
    }

    [Fact]
    public void CoverArtIsNeverTheVideo()
    {
        var cover = """{ "index": 0, "codec_type": "video", "codec_name": "mjpeg", "width": 600, "height": 600, "pix_fmt": "yuvj420p", "disposition": { "attached_pic": 1 } }""";
        var r = ProbeParser.Parse(Json(cover + "," + Video.Replace("\"index\": 0", "\"index\": 1")));
        Assert.Equal(1, r.Info!.VideoStreamIndex);
        Assert.Equal(1920, r.Info.Width);
    }

    [Fact]
    public void OnlyCoverArtIsUnreadable()
    {
        var cover = """{ "index": 0, "codec_type": "video", "codec_name": "mjpeg", "width": 600, "height": 600, "disposition": { "attached_pic": 1 } }""";
        Assert.Equal(ProbeParser.MsgUnreadable, ProbeParser.Parse(Json(cover)).Refusal);
    }

    [Theory]
    [InlineData("\"color_transfer\": \"smpte2084\",")]
    [InlineData("\"color_transfer\": \"arib-std-b67\",")]
    [InlineData("\"color_primaries\": \"bt2020\",")]
    public void HdrIsRefused(string tag) =>
        Assert.Equal(ProbeParser.MsgHdr, ProbeParser.Parse(Json(Video.Replace("\"pix_fmt\"", tag + " \"pix_fmt\""))).Refusal);

    [Fact]
    public void TenBitIsRefused()
    {
        var v = Video.Replace("\"yuv420p\"", "\"yuv420p10le\"").Replace("\"bits_per_raw_sample\": \"8\",", "");
        Assert.Equal(ProbeParser.MsgTenBit, ProbeParser.Parse(Json(v)).Refusal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{ "streams": [] }""")]
    public void DamagedIsUnreadable(string json) => Assert.Equal(ProbeParser.MsgUnreadable, ProbeParser.Parse(json).Refusal);

    [Fact]
    public void MissingDurationIsUnreadable() =>
        Assert.Equal(ProbeParser.MsgUnreadable, ProbeParser.Parse(Json(Video, "{}")).Refusal);

    [Fact]
    public void DurationFallsBackToStream()
    {
        var v = Video.Replace("\"pix_fmt\"", "\"duration\": \"5.5\", \"pix_fmt\"");
        Assert.Equal(5.5, ProbeParser.Parse(Json(v, "{}")).Info!.DurationSec);
    }

    [Fact]
    public void TracksAndMainAudio()
    {
        var a1 = """{ "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "tags": { "language": "eng" }, "disposition": { "default": 0 } }""";
        var a2 = """{ "index": 2, "codec_type": "audio", "codec_name": "ac3", "channels": 6, "tags": { "language": "ben" }, "disposition": { "default": 1 } }""";
        var s1 = """{ "index": 3, "codec_type": "subtitle", "codec_name": "subrip", "disposition": { "default": 0, "forced": 1 } }""";
        var s2 = """{ "index": 4, "codec_type": "subtitle", "codec_name": "hdmv_pgs_subtitle", "disposition": { "default": 0 } }""";
        var r = ProbeParser.Parse(Json(string.Join(",", Video, a1, a2, s1, s2)));
        Assert.Equal(2, r.Info!.Audio.Count);
        Assert.Equal(2, r.Info.MainAudio!.Index); // the one flagged default
        Assert.True(r.Info.Subtitles[0].IsText);
        Assert.True(r.Info.Subtitles[0].IsForced);
        Assert.False(r.Info.Subtitles[1].IsText);
    }

    [Fact]
    public void MainAudioWithoutDefaultIsFirst()
    {
        var a1 = """{ "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2 }""";
        var a2 = """{ "index": 2, "codec_type": "audio", "codec_name": "aac", "channels": 2 }""";
        Assert.Equal(1, ProbeParser.Parse(Json(string.Join(",", Video, a1, a2))).Info!.MainAudio!.Index);
    }

    [Fact]
    public void TwoDefaultsPicksFirstDefault()
    {
        var a1 = """{ "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "disposition": { "default": 1 } }""";
        var a2 = """{ "index": 2, "codec_type": "audio", "codec_name": "aac", "channels": 2, "disposition": { "default": 1 } }""";
        Assert.Equal(1, ProbeParser.Parse(Json(string.Join(",", Video, a1, a2))).Info!.MainAudio!.Index);
    }

    [Fact]
    public void ReadsOurTag()
    {
        var r = ProbeParser.Parse(Json(Video, """{ "duration": "3", "tags": { "comment": "ATS Encoder 1.0.0; quality=max" } }"""));
        Assert.Equal("ATS Encoder 1.0.0; quality=max", r.Info!.AtsTag);
        // Copies made before the rename still count as ours.
        var old = ProbeParser.Parse(Json(Video, """{ "duration": "3", "tags": { "comment": "Easy Video Encoder 2.0.0; quality=high" } }"""));
        Assert.Equal("Easy Video Encoder 2.0.0; quality=high", old.Info!.AtsTag);
        Assert.Null(ProbeParser.Parse(Json(Video, """{ "duration": "3", "tags": { "comment": "something else" } }""")).Info!.AtsTag);
    }
}

public class NamingTests
{
    [Theory]
    [InlineData(@"C:\v\holiday.mp4", Quality.Maximum, 1, "holiday - ats-max.mp4")]
    [InlineData(@"C:\v\clip.mkv", Quality.Smallest, 1, "clip - ats-smallest.mp4")]
    [InlineData(@"C:\v\ছুটির দিন.mov", Quality.High, 2, "ছুটির দিন - ats-high (2).mp4")]
    [InlineData(@"C:\v\a (2).mp4", Quality.Balanced, 3, "a (2) - ats-balanced (3).mp4")]
    public void FileNames(string src, Quality q, int n, string expected) => Assert.Equal(expected, OutputNamer.FileName(src, q, n));

    [Fact]
    public void CollisionsGetANumber()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"D:\out\x - ats-max.mp4",
            @"D:\out\x - ats-max (2).mp4.part.mp4", // someone else's temp file blocks that number too
        };
        Assert.Equal(@"D:\out\x - ats-max (3).mp4", OutputNamer.FreePath(@"D:\out", @"C:\in\x.mp4", Quality.Maximum, taken.Contains));
    }

    [Theory]
    [InlineData("clip - ats-max.mp4", true)]
    [InlineData("clip - ATS-High (12).MP4", true)]
    [InlineData("clip - ats-smallest (2).mp4", true)]
    [InlineData("clip - ats-max.mkv", false)]
    [InlineData("clip - optimized.mp4", false)]
    [InlineData("clip-ats-max.mp4", false)]
    public void OwnOutputByName(string name, bool expected) => Assert.Equal(expected, OutputNamer.LooksLikeOwnOutput(name));

    [Fact]
    public void AlreadyEncodedMessageNamesQualityAndOriginal()
    {
        var dir = Directory.CreateTempSubdirectory("ats-test-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "Dec 024.mov"), "original");
            var copy = Path.Combine(dir, "Dec 024 - ats-max (2).mp4");
            var msg = OutputNamer.AlreadyEncodedMessage(copy, "ATS Encoder 1.0.0; quality=max");
            Assert.StartsWith("Compress the original instead: Dec 024.mov.", msg);
            Assert.Contains("at Maximum quality", msg);

            // Renamed copy: no original to point at, and an unknown quality is left out.
            var renamed = OutputNamer.AlreadyEncodedMessage(Path.Combine(dir, "holiday.mp4"), "Easy Video Encoder 2.0.0");
            Assert.StartsWith("Compress the original video instead.", renamed);
            Assert.Contains("ATS Encoder already made this copy.", renamed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void DeliverNeverOverwrites()
    {
        var dir = Directory.CreateTempSubdirectory("ats-test-").FullName;
        try
        {
            var existing = Path.Combine(dir, "v - ats-max.mp4");
            File.WriteAllText(existing, "original output");
            var tmp = Path.Combine(dir, "tmp.part.mp4");
            File.WriteAllText(tmp, "new");
            var final = OutputNamer.Deliver(tmp, dir, @"C:\x\v.mp4", Quality.Maximum);
            Assert.Equal(Path.Combine(dir, "v - ats-max (2).mp4"), final);
            Assert.Equal("original output", File.ReadAllText(existing));
            Assert.False(File.Exists(tmp));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class SizeTests
{
    static SizeEstimate Est(long max, long high, long bal, long small) => new(new Dictionary<Quality, long>
    {
        [Quality.Maximum] = max, [Quality.High] = high, [Quality.Balanced] = bal, [Quality.Smallest] = small,
    }, DateTime.UtcNow);

    [Fact] public void AllFitStartsAtMaximum() => Assert.Equal(Quality.Maximum, SizeMath.PickStart(Est(100, 90, 80, 70), 200));
    [Fact] public void NoneFitStartsAtSmallest() => Assert.Equal(Quality.Smallest, SizeMath.PickStart(Est(400, 390, 380, 370), 200));
    static Job Row(Quality q, SizeEstimate? e, long? limit = null) =>
        new() { SourcePath = @"C:\v\a.mp4", SourceBytes = 1000, Quality = q, Estimate = e, SizeLimitBytes = limit, Status = JobStatus.Ready };

    [Fact]
    public void AlreadyCompressedIsUntickedAndStaysOff()
    {
        var j = Row(Quality.Maximum, Est(950, 900, 850, 800)); // 5% at Maximum
        Assert.True(AlreadyCompressed.Looks(j));
        Assert.Equal("A new copy would save only about 5%.", AlreadyCompressed.Message(j));
        AlreadyCompressed.Apply(j);
        Assert.False(j.Ticked);
        AlreadyCompressed.Apply(j);
        Assert.False(j.Ticked); // nothing ticks it again
    }

    [Fact]
    public void WorthwhileRowIsLeftAloneAndNoEstimateNeverSkips()
    {
        var j = Row(Quality.Smallest, Est(950, 900, 850, 800)); // 20% at Smallest
        AlreadyCompressed.Apply(j);
        Assert.True(j.Ticked);
        Assert.False(AlreadyCompressed.Looks(Row(Quality.Maximum, null)));
        Assert.Contains("larger", AlreadyCompressed.Message(Row(Quality.Smallest, Est(1300, 1200, 1100, 1000))));
    }

    [Fact] public void MissingEstimateStartsAtMaximum() => Assert.Equal(Quality.Maximum, SizeMath.PickStart(null, 200));

    [Fact]
    public void MarginIsFivePercent()
    {
        Assert.Equal(Quality.High, SizeMath.PickStart(Est(191, 190, 100, 90), 200));      // 191 > 190 = 200 × 0.95
        Assert.Equal(Quality.Maximum, SizeMath.PickStart(Est(190, 180, 100, 90), 200));
    }

    [Fact]
    public void InterpolationIsGeometric()
    {
        var r = SizeMath.Interpolate(0.4, 0.2);
        Assert.Equal(0.4, r[Quality.Maximum]);
        Assert.Equal(0.2, r[Quality.Smallest]);
        Assert.Equal(0.4 * Math.Pow(0.5, 1.0 / 3), r[Quality.High], 6);
        Assert.Equal(0.4 * Math.Pow(0.5, 2.0 / 3), r[Quality.Balanced], 6);
        Assert.True(r[Quality.High] > r[Quality.Balanced]);
    }

    [Fact]
    public void GraphicsChipInterpolationFollowsItsQualityValues()
    {
        // Quick Sync levels 18, 20, 21, 23: High sits 2/5 of the way, Balanced 3/5.
        var r = SizeMath.Interpolate(0.4, 0.2, VideoEncoder.QuickSync);
        Assert.Equal(0.4 * Math.Pow(0.5, 0.4), r[Quality.High], 6);
        Assert.Equal(0.4 * Math.Pow(0.5, 0.6), r[Quality.Balanced], 6);
        Assert.Equal(0.2, r[Quality.Smallest]);
    }

    [Fact]
    public void EstimateAddsAudioAndContainer()
    {
        var p = new ProbeInfo(0, "h264", 1920, 1080, 30, 100, "yuv420p", 8, null, null, 0,
            [new AudioTrack(1, "aac", 2, null, null, true, 256_000), new AudioTrack(2, "ac3", 6, null, null, false, 448_000)],
            [], null, 200_000_000, 8_000_000);
        var e = SizeMath.Build(p, 0.5, 0.25, DateTime.UtcNow);
        long video = 100_000_000; // 8 Mbps × 100 s
        long audio = 128_000 / 8 * 100; // only the main track is kept in version 1
        Assert.Equal((long)((0.5 * video + audio) * 1.01), e.Bytes[Quality.Maximum]);
    }

    [Theory]
    [InlineData("200", true, 200)]
    [InlineData(" 1 ", true, 1)]
    [InlineData("100000", true, 100000)]
    [InlineData("100,000", true, 100000)]
    [InlineData("0", false, 0)]
    [InlineData("100001", false, 0)]
    [InlineData("1.5", false, 0)]
    [InlineData("-5", false, 0)]
    [InlineData("", false, 0)]
    [InlineData("abc", false, 0)]
    public void LimitValidation(string text, bool ok, int mb)
    {
        Assert.Equal(ok, Units.TryParseLimitMb(text, out var v));
        if (ok) Assert.Equal(mb, v);
    }
}

public class ArgsTests
{
    [Fact]
    public void GraphicsChipEncodeUsesQuickSyncAndTagsTheFile()
    {
        var a = FfmpegArgs.Encode("in.mp4", Probe(), Quality.Balanced, "o.mp4", "1.0.0", encoder: VideoEncoder.QuickSync);
        var s = string.Join(" ", a);
        Assert.Contains("-c:v h264_qsv -preset medium -global_quality 21 -pix_fmt nv12 -fps_mode passthrough", s);
        Assert.DoesNotContain("libx264", s);
        Assert.DoesNotContain("-crf", s);
        Assert.Contains("comment=ATS Encoder 1.0.0; quality=balanced; encoder=qsv", a);
    }

    [Fact]
    public void ProcessorEncodeIsUnchanged()
    {
        var a = FfmpegArgs.Encode("in.mp4", Probe(), Quality.High, "o.mp4", "1.0.0");
        Assert.Contains("-c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p -fps_mode passthrough", string.Join(" ", a));
        Assert.Contains("comment=ATS Encoder 1.0.0; quality=high", a);
    }

    [Fact]
    public void GraphicsChipSampleEncodesMaximumAndSmallestOnTheChip()
    {
        var a = FfmpegArgs.Sample("in.mp4", 0, 10, 60, "c.mkv", "a.mkv", "b.mkv", singleThread: true, VideoEncoder.QuickSync);
        var s = string.Join(" ", a);
        Assert.Contains("-global_quality 18", s);
        Assert.Contains("-global_quality 23", s);
        Assert.DoesNotContain("-threads", a); // the chip has no thread setting
    }

    [Fact]
    public void QualityTagStillParsesWithEncoder()
    {
        var msg = OutputNamer.AlreadyEncodedMessage("C:/v/a - ats-max.mp4", "ATS Encoder 1.0.0; quality=max; encoder=qsv");
        Assert.Contains("at Maximum quality", msg);
    }

    static ProbeInfo Probe(params AudioTrack[] audio) =>
        new(2, "h264", 1280, 720, 30, 60, "yuv420p", 8, null, null, 0, audio, [], null, 1000, null);

    [Fact]
    public void EncodeMapsByAbsoluteIndex()
    {
        var a = FfmpegArgs.Encode("in put.mov", Probe(new AudioTrack(5, "aac", 2, null, null, false, null), new AudioTrack(7, "aac", 2, null, null, true, null)),
            Quality.High, "out.part.mp4", "1.0.0");
        var s = string.Join(" ", a);
        Assert.Contains("-map 0:2 -map 0:7", s); // video by index, main (default) audio track only
        Assert.DoesNotContain("0:5", s);
        Assert.Contains("-crf 18", s);
        Assert.Contains("-n", a);
        Assert.Contains("in put.mov", a); // one list item, spaces kept
        Assert.Contains("comment=ATS Encoder 1.0.0; quality=high", a);
        Assert.Contains("-b:a:0 128k", s);
        Assert.DoesNotContain("maxrate", s);
        Assert.Equal("out.part.mp4", a[^1]);
    }

    [Fact]
    public void NoAudioMeansNoAudioOptions()
    {
        var s = string.Join(" ", FfmpegArgs.Encode("in.mp4", Probe(), Quality.Maximum, "o.mp4", "1.0.0"));
        Assert.DoesNotContain("-c:a", s);
        Assert.DoesNotContain("-map 0:a", s);
    }

    [Theory]
    [InlineData(1, 128)]
    [InlineData(2, 128)]
    [InlineData(3, 192)]
    [InlineData(6, 384)]
    [InlineData(8, 512)]
    public void SurroundBitrate(int channels, int kbps) => Assert.Equal(kbps, FfmpegArgs.AudioKbps(channels));

    [Fact]
    public void ThumbnailSeeksToTenPercentAndFitsBox()
    {
        var a = FfmpegArgs.Thumbnail(@"C:\v\in put.mkv", 125, 640, @"C:\t\o.jpg");
        Assert.Equal("12.5", a[Array.IndexOf(a, "-ss") + 1]);
        Assert.True(Array.IndexOf(a, "-ss") < Array.IndexOf(a, "-i"), "-ss must come before -i for a fast seek");
        Assert.Equal(@"C:\v\in put.mkv", a[Array.IndexOf(a, "-i") + 1]);
        Assert.Equal("scale=w='min(640,iw)':h='min(640,ih)':force_original_aspect_ratio=decrease", a[Array.IndexOf(a, "-vf") + 1]);
        Assert.Equal(@"C:\t\o.jpg", a[^1]);
        var unknown = FfmpegArgs.Thumbnail("x.mp4", 0, 640, "o.jpg"); // no duration yet: the first frame
        Assert.Equal("0", unknown[Array.IndexOf(unknown, "-ss") + 1]);
    }

    [Fact]
    public void SsimNotAtErrorLogLevel()
    {
        var a = FfmpegArgs.Ssim("o.mp4", "i.mkv", 3);
        Assert.DoesNotContain("-loglevel", a);
        Assert.Contains(a, x => x.Contains("[1:3]settb=AVTB") && x.EndsWith("ssim=ts_sync_mode=nearest"));
    }

    [Fact]
    public void ParsesSsimAndProgress()
    {
        Assert.Equal(0.991234, FfmpegArgs.ParseSsim(["[Parsed_ssim_4 @ 0x1] SSIM Y:0.99 (20.1) U:0.99 V:0.99 All:0.991234 (20.5)"]));
        Assert.Null(FfmpegArgs.ParseSsim(["nothing here"]));
        Assert.Equal(1.5, FfmpegArgs.ParseProgressSeconds("out_time_us=1500000"));
        Assert.Null(FfmpegArgs.ParseProgressSeconds("out_time_us=N/A"));
        Assert.Null(FfmpegArgs.ParseProgressSeconds("frame=10"));
    }

    [Fact]
    public void SampleIsOneRunWithThreeOutputs()
    {
        var a = FfmpegArgs.Sample("in put.mp4", 2, 46.6, 120, "c.mkv", "a.mkv", "b.mkv", singleThread: true);
        var s = string.Join(" ", a);
        Assert.Contains("-noaccurate_seek -ss 46.6 -i", s);
        Assert.Contains("-map 0:2 -frames:v 120 -c copy c.mkv", s);
        Assert.Contains("-crf 17", s);
        Assert.Contains("-crf 20", s);
        Assert.Equal(3, a.Count(x => x == "-frames:v"));
        Assert.Equal(2, a.Count(x => x == "-threads"));
        Assert.DoesNotContain("-t", a); // a time limit lets the copy run longer than the encodes
        Assert.Contains("-progress pipe:1", s);
        Assert.True(a.IndexOf("a.mkv") < a.IndexOf("c.mkv")); // an encode first, so progress follows the slow part
        Assert.Equal("c.mkv", a[^1]);
        Assert.Equal(42, FfmpegArgs.ParseProgressFrame("frame=42"));
        Assert.Null(FfmpegArgs.ParseProgressFrame("fps=30"));
    }

    [Theory]
    [InlineData(1.0, new[] { 0.0 })]
    [InlineData(12.0, new[] { 5.0 })]
    [InlineData(29.0, new[] { 13.5 })]
    [InlineData(100.0, new[] { 20.0, 50.0, 80.0 })]
    public void SampleStarts(double dur, double[] expected) => Assert.Equal(expected, FfmpegEngine.SampleStarts(dur));
}

public class LaunchAndMenuTests
{
    [Fact]
    public void ParsesRightClickArguments()
    {
        var r = LaunchRequest.Parse(["--quality", "high", "--start", "--path", @"C:\v\a b.mp4"]);
        Assert.Equal("high", r.Quality);
        Assert.True(r.Start);
        Assert.False(r.SizeLimit);
        Assert.Equal([@"C:\v\a b.mp4"], r.Paths);
    }

    [Fact]
    public void ReadsAndDeletesPathsFile()
    {
        var f = Path.Combine(Path.GetTempPath(), $"ats-{Guid.NewGuid()}.txt");
        File.WriteAllText(f, "C:\\a.mp4\nC:\\ভিডিও.mkv\n", new System.Text.UTF8Encoding(false));
        var r = LaunchRequest.Parse(["--paths-file", f, "--size-limit", "--start"]);
        Assert.Equal(["C:\\a.mp4", "C:\\ভিডিও.mkv"], r.Paths);
        Assert.True(r.SizeLimit);
        Assert.False(File.Exists(f));
    }

    static ContextMenuSettings Menu(bool on, params string[] choices) => new() { Enabled = on, Choices = [.. choices], ShowOpen = true };

    [Fact] public void MenuOff() => Assert.Empty(ShellMenu.Items(Menu(false, "max"), 200, true));
    [Fact] public void MenuNoChoicesIsInvalid() { Assert.False(Menu(true).IsValid); Assert.Empty(ShellMenu.Items(Menu(true), 200, true)); }

    [Fact]
    public void OneChoiceIsASingleItemWithoutOpen()
    {
        var items = ShellMenu.Items(Menu(true, "under"), 250, true);
        Assert.Single(items);
        Assert.Equal("ATS Encoder: Under 250 MB", items[0].Title);
        Assert.Contains("--size-limit", items[0].Arguments);
    }

    [Fact]
    public void FiveChoicesInOrderThenOpen()
    {
        var items = ShellMenu.Items(Menu(true, "under", "smallest", "max", "high", "balanced"), 200, true);
        Assert.Equal(["Maximum quality (about 70% smaller)", "High quality (about 75% smaller)", "Balanced quality (about 79% smaller)",
            "Smallest file (about 82% smaller)", "Under 200 MB", "Open in ATS Encoder"], items.Select(i => i.Title));
        Assert.Equal(items.Select(i => i.Key).Order(StringComparer.Ordinal), items.Select(i => i.Key)); // registry sorts by key
    }

    [Fact]
    public void TwoChoicesWithoutOpen()
    {
        var m = Menu(true, "max", "high");
        m.ShowOpen = false;
        Assert.Equal(2, ShellMenu.Items(m, 200, true).Count);
    }

    [Fact]
    public void MenuFileFromSettings()
    {
        var s = new Settings();
        s.ContextMenu.Choices = ["under", "max"];
        var m = MenuFile.From(s);
        Assert.Equal(["max", "under"], m.Choices);
        Assert.Equal(200, m.SizeLimitMb);
    }
}

public class BuildAndSettingsTests
{
    [Fact]
    public void ReleaseNotesHaveCurrentVersion() => Assert.NotNull(BuildInfo.CurrentNotes);

    [Fact]
    public void BuildInfoIsEmbedded()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+$", BuildInfo.Version);
        Assert.Equal(typeof(BuildInfo).Assembly.GetName().Version!.ToString(3), BuildInfo.Version);
        Assert.NotEqual("unknown", BuildInfo.Ffmpeg.Version);
    }

    [Theory]
    [InlineData(null, "1.0.0", false)]    // fresh install
    [InlineData("1.0.0", "1.0.0", false)] // same version
    [InlineData("1.0.0", "1.1.0", true)]  // update
    [InlineData("2.0.0", "1.1.0", false)] // downgrade
    [InlineData("1.9.0", "1.10.0", true)] // numeric, not text, comparison
    public void WhatsNewBanner(string? last, string current, bool show) => Assert.Equal(show, BuildInfo.ShouldShowWhatsNew(last, current));

    [Fact]
    public void DamagedSettingsFallBackAndAreRenamed()
    {
        var dir = Directory.CreateTempSubdirectory("ats-test-").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "{ not json");
            var s = SettingsStore.Load(path);
            Assert.Equal("max", s.DefaultQuality);
            Assert.True(File.Exists(Path.Combine(dir, "settings.bad.json")));
            Assert.False(File.Exists(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("{}", "system")] // settings saved before themes existed
    [InlineData("{\"theme\":\"dark\"}", "dark")]
    [InlineData("{\"theme\":\"light\"}", "light")]
    [InlineData("{\"theme\":\"purple\"}", "system")]
    [InlineData("{\"theme\":null}", "system")]
    public void ThemeFallsBackToTheWindowsOne(string json, string expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, json);
            Assert.Equal(expected, SettingsStore.Load(path).Theme);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SettingsRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory("ats-test-").FullName;
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var s = new Settings { DefaultQuality = "balanced" };
            s.DefaultSizeLimit.Enabled = true;
            s.ContextMenu.Choices = ["max", "under"];
            SettingsStore.Save(s, path);
            var text = File.ReadAllText(path);
            Assert.Contains("\"defaultSizeLimit\"", text);
            var back = SettingsStore.Load(path);
            Assert.Equal("balanced", back.DefaultQuality);
            Assert.True(back.DefaultSizeLimit.Enabled);
            Assert.Equal(["max", "under"], back.ContextMenu.Choices);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class TrackTests
{
    static readonly AudioTrack Eng = new(1, "aac", 2, "eng", "Main", false, null);
    static readonly AudioTrack Ben = new(2, "ac3", 6, "ben", null, true, null);
    static readonly AudioTrack Com = new(3, "aac", 2, "eng", "Commentary", false, null);
    static readonly SubtitleTrack SrtEn = new(4, "subrip", true, "eng", null, false, false);
    static readonly SubtitleTrack Pgs = new(5, "hdmv_pgs_subtitle", false, "eng", null, false, false);
    static readonly SubtitleTrack AssBn = new(6, "ass", true, "ben", "Signs", false, true);

    static ProbeInfo P(AudioTrack[] audio, SubtitleTrack[] subs, int video = 0) =>
        new(video, "h264", 1920, 1080, 30, 100, "yuv420p", 8, null, null, 0, audio, subs, null, 100_000_000, 4_000_000);

    static readonly ProbeInfo Multi = P([Eng, Ben, Com], [SrtEn, Pgs, AssBn]);

    [Fact]
    public void MainOnlyKeepsTheDefaultTrack()
    {
        var plan = TrackPlanner.Plan(Multi, TrackPlanner.FromSettings(Multi, "main", "drop"));
        Assert.Equal([Ben], plan.Audio);
        Assert.Same(Ben, plan.DefaultAudio);
        Assert.Empty(plan.Subtitles);
    }

    [Theory]
    [InlineData(false, false, 1)] // no default flag: the first track
    [InlineData(false, true, 2)]  // default on the second track
    [InlineData(true, true, 1)]   // two flagged: the first of them
    public void MainTrackSelection(bool firstDefault, bool secondDefault, int expected)
    {
        var p = P([Eng with { IsDefault = firstDefault }, Ben with { IsDefault = secondDefault }], []);
        Assert.Equal(expected, p.MainAudio!.Index);
    }

    [Fact]
    public void AllTracksAndTextSubtitles()
    {
        var plan = TrackPlanner.Plan(Multi, TrackPlanner.FromSettings(Multi, "all", "keepText"));
        Assert.Equal([1, 2, 3], plan.Audio.Select(a => a.Index));
        Assert.Equal(2, plan.DefaultAudio!.Index); // still the main track
        Assert.Equal([4, 6], plan.Subtitles.Select(s => s.Index)); // never the picture track
    }

    [Fact]
    public void PictureSubtitlesAreNeverKeptEvenIfAsked()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([1], 1, [5]));
        Assert.Empty(plan.Subtitles);
    }

    [Fact]
    public void PlaysFirstFallsBackToTheFirstKeptTrack()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([1, 3], 2, []));
        Assert.Equal(1, plan.DefaultAudio!.Index);
    }

    [Fact]
    public void Warnings()
    {
        Assert.Equal("Only one audio track is kept. Subtitles are not kept.", TrackPlanner.Warning(Multi, TrackPlanner.FromSettings(Multi, "main", "drop")));
        Assert.Equal("Picture subtitles can't be kept in MP4 (1 dropped).", TrackPlanner.Warning(Multi, TrackPlanner.FromSettings(Multi, "all", "keepText")));
        Assert.Equal("The copy will have no sound.", TrackPlanner.Warning(P([Eng], []), new TrackChoice([], null, [])));
        Assert.Null(TrackPlanner.Warning(P([Eng], []), null));
    }

    [Fact]
    public void ArgsMapTracksAndWriteTags()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([1, 2], 1, [4, 6]));
        var a = FfmpegArgs.Encode("in.mkv", Multi, Quality.Maximum, "o.mp4", "2.0.0", plan: plan);
        var s = string.Join(" ", a);
        Assert.Contains("-map 0:0 -map 0:1 -map 0:2 -map 0:4 -map 0:6", s);
        Assert.Contains("-b:a:0 128k -b:a:1 384k", s);
        Assert.Contains("-c:s mov_text", s);
        Assert.Contains("-metadata:s:a:0 language=eng -metadata:s:a:0 title=Main -metadata:s:a:0 handler_name=Main -disposition:a:0 default", s);
        Assert.Contains("-metadata:s:a:1 language=ben -disposition:a:1 0", s);
        Assert.Contains("-metadata:s:s:1 title=Signs -metadata:s:s:1 handler_name=Signs -disposition:s:1 forced", s);
        Assert.Contains("-disposition:s:0 0", s);
    }

    [Fact]
    public void NoAudioChoiceLeavesOutAudio()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([], null, []));
        var s = string.Join(" ", FfmpegArgs.Encode("in.mkv", Multi, Quality.Maximum, "o.mp4", "2.0.0", plan: plan));
        Assert.DoesNotContain("-c:a", s);
        Assert.DoesNotContain("-map 0:1", s);
    }

    [Fact]
    public void JoinMapsSubtitlesFromTheOriginal()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([2], 2, [4]));
        var s = string.Join(" ", FfmpegArgs.JoinSegments("v.ts", "a.m4a", "in.mkv", Quality.High, VideoEncoder.Processor, "o.mp4", "2.0.0", 10, plan));
        Assert.Contains("-map 0:v:0 -map 1:a -map 2:4 -c copy -c:s mov_text", s);
        Assert.Contains("-disposition:a:0 default", s);
        Assert.Contains("-map_metadata 2", s);
    }

    [Fact]
    public void AudioPassUsesThePlan()
    {
        var plan = TrackPlanner.Plan(Multi, new TrackChoice([1, 3], 3, []));
        var s = string.Join(" ", FfmpegArgs.EncodeAudio("in.mkv", plan, "a.m4a"));
        Assert.Contains("-map 0:1 -map 0:3 -vn -sn -dn -c:a aac -ar 48000 -b:a:0 128k -b:a:1 128k", s);
    }

    [Fact]
    public void SignatureAndCopyByPosition()
    {
        // The same layout with different stream numbers, as in another episode.
        var other = P([Eng with { Index = 2 }, Ben with { Index = 3 }, Com with { Index = 4 }],
            [SrtEn with { Index = 5 }, Pgs with { Index = 6 }, AssBn with { Index = 7 }], video: 1);
        Assert.Equal(TrackPlanner.Signature(Multi), TrackPlanner.Signature(other));
        var c = TrackPlanner.CopyTo(new TrackChoice([1, 3], 3, [6]), Multi, other)!;
        Assert.Equal([2, 4], c.AudioIndexes);
        Assert.Equal(4, c.DefaultAudioIndex);
        Assert.Equal([7], c.SubtitleIndexes);

        var different = P([Eng, Ben], []);
        Assert.NotEqual(TrackPlanner.Signature(Multi), TrackPlanner.Signature(different));
        Assert.Null(TrackPlanner.CopyTo(new TrackChoice([1], 1, []), Multi, different));
    }

    [Fact]
    public void SameIgnoresOrder()
    {
        Assert.True(TrackPlanner.Same(new TrackChoice([1, 2], 1, [4]), new TrackChoice([2, 1], 1, [4])));
        Assert.False(TrackPlanner.Same(new TrackChoice([1, 2], 1, []), new TrackChoice([1, 2], 2, [])));
        Assert.False(TrackPlanner.Same(null, new TrackChoice([], null, [])));
    }

    [Fact]
    public void EstimateFollowsKeptTracks()
    {
        var job = new Job { SourcePath = "x.mkv", SourceBytes = 100_000_000, Probe = Multi };
        job.Estimate = SizeMath.Build(Multi, 0.5, 0.25, DateTime.UtcNow); // counted the main 5.1 track: 384 kbps
        long mainOnly = job.Estimate!.Bytes[Quality.Maximum];
        job.KeptTracks = new TrackChoice([1, 2, 3], 2, []); // + two stereo tracks at 128 kbps for 100 s
        long extra = 2 * 128_000 / 8 * 100;
        Assert.Equal(mainOnly + (long)(extra * 1.01), job.Estimate!.Bytes[Quality.Maximum]);
        job.KeptTracks = new TrackChoice([2], 2, []);
        Assert.Equal(mainOnly, job.Estimate!.Bytes[Quality.Maximum]);
    }

    [Fact]
    public void LanguageNames()
    {
        Assert.Equal("English", TrackPlanner.LanguageName("eng"));
        Assert.Equal("Bangla", TrackPlanner.LanguageName("ben"), ignoreCase: true, ignoreWhiteSpaceDifferences: true);
        Assert.Equal("Unknown language", TrackPlanner.LanguageName(null));
        Assert.Equal("xyz", TrackPlanner.LanguageName("xyz"));
    }
}

public class FinishActionTests
{
    [Fact]
    public void RunsAfterTheWholeQueueEvenWithFailures()
    {
        var s = new QueueSummary(Done: 2, Failed: 1, Skipped: 0, Cancelled: 0, BytesSaved: 10, WasCancelled: false);
        Assert.True(FinishActions.ShouldRun(FinishAction.ShutDown, s));
        Assert.False(FinishActions.ShouldRun(FinishAction.Nothing, s));
    }

    [Fact]
    public void CancelOrPauseCancelsTheAction()
    {
        Assert.False(FinishActions.ShouldRun(FinishAction.Sleep, new QueueSummary(1, 0, 0, 1, 0, WasCancelled: true)));
        Assert.False(FinishActions.ShouldRun(FinishAction.Sleep, new QueueSummary(1, 0, 0, 0, 0, false, Paused: 1)));
    }

    [Fact]
    public void ChoicesStartWithDoNothingAndHideHibernateWhenNotAllowed()
    {
        var a = FinishActions.Available();
        Assert.Equal(FinishAction.Nothing, a[0]);
        Assert.Equal(FinishActions.HibernateAllowed(), a.Contains(FinishAction.Hibernate));
        Assert.Contains(FinishAction.ShutDown, a);
    }

    [Fact]
    public void CountdownText()
    {
        Assert.Equal("The computer will go to sleep in 1 second.", FinishAction.Sleep.CountdownText(1));
        Assert.StartsWith("The computer will shut down in 60 seconds.", FinishAction.ShutDown.CountdownText(60));
    }
}

public sealed class HistoryTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("ats-history-").FullName;
    HistoryStore Store => new(Path.Combine(_dir, "history.db"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    static FileResult F(string name, JobStatus st, long before, long? after, int sec = 10, string? msg = null, int audio = 1, int subs = 0) =>
        new($@"C:\Videos\{name}", after is null ? null : $@"C:\Videos\{name} - ats-max.mp4", before, after, "max", null, before / 2,
            after is null ? null : 0.991, sec, st, msg, audio, subs);

    static readonly FileResult[] Sample =
    [
        F("ছুটির দিন.mp4", JobStatus.Done, 800 * Units.MB, 200 * Units.MB, audio: 2, subs: 1),
        F("b.mp4", JobStatus.OverSizeLimit, 600 * Units.MB, 250 * Units.MB),
        F("c.mov", JobStatus.Done, 1016 * Units.MB, 300 * Units.MB),
        F("d.mkv", JobStatus.Failed, 500 * Units.MB, null, msg: "The encoder stopped."),
        F("e.mp4", JobStatus.AlreadySmall, 40 * Units.MB, null),
    ];

    [Fact]
    public void TotalsCountOnlyFilesWithACopy()
    {
        var t = ReportTotals.From(Sample);
        Assert.Equal((5, 3, 1, 1), (t.Files, t.Done, t.Failed, t.Skipped));
        Assert.Equal(2416 * Units.MB, t.BytesBefore); // the mockup's 2,416 MB for three done files
        Assert.Equal(750 * Units.MB, t.BytesAfter);
        Assert.Equal((2416 - 750) * 100.0 / 2416, t.SavedPercent, 6);
    }

    [Fact]
    public void SqlTotalsMatchTheRowsAndSurviveReopening()
    {
        var h = Store;
        h.StartRun("r1", new DateTime(2026, 12, 17, 15, 21, 0, DateTimeKind.Utc), "max", "sameAsOriginal");
        foreach (var f in Sample) h.AddFile("r1", f);
        h.FinishRun("r1", new DateTime(2026, 12, 17, 16, 0, 0, DateTimeKind.Utc), cancelled: false);

        var run = Assert.Single(Store.Runs()); // a new store on the same file, as after a restart
        var files = Store.Files("r1");
        Assert.Equal(ReportTotals.From(files), run.Totals);
        Assert.Equal(ReportTotals.From(Sample), run.Totals);
        Assert.Equal(Sample, files);
        Assert.Equal("Maximum", run.TargetText);
        Assert.Equal("1 failed", run.ResultText);
    }

    [Fact]
    public void SearchMatchesFileNamesAndDateFilterWorks()
    {
        var h = Store;
        h.StartRun("old", DateTime.UtcNow.AddDays(-40), "under 200", "folder");
        h.AddFile("old", F("Holiday.MP4", JobStatus.Done, 100, 50));
        h.StartRun("new", DateTime.UtcNow.AddDays(-1), "mixed", "folder");
        h.AddFile("new", F("ছুটির দিন.mp4", JobStatus.Done, 100, 50));
        h.StartRun("empty", DateTime.UtcNow, "max", "folder"); // no files: not listed

        Assert.Equal(["new", "old"], h.Runs().Select(r => r.Id));
        Assert.Equal(["old"], h.Runs("holiday").Select(r => r.Id));
        Assert.Equal(["new"], h.Runs("ছুটির").Select(r => r.Id));
        Assert.Empty(h.Runs("Videos")); // the folder doesn't count
        Assert.Equal(["new"], h.Runs(sinceUtc: DateTime.UtcNow.AddDays(-7)).Select(r => r.Id));
        Assert.Equal("Under 200 MB", h.Runs()[1].TargetText);
        Assert.Equal("Didn't finish", h.Runs()[0].ResultText);
    }

    [Fact]
    public void ClearRemovesRowsButNoFiles()
    {
        var video = Path.Combine(_dir, "keep.mp4");
        File.WriteAllBytes(video, [1, 2, 3]);
        var h = Store;
        h.StartRun("r", DateTime.UtcNow, "max", "folder");
        h.AddFile("r", F("keep.mp4", JobStatus.Done, 3, 1) with { SourcePath = video, OutputPath = video });
        h.Clear();
        Assert.Empty(h.Runs());
        Assert.Empty(h.Files("r"));
        Assert.True(File.Exists(video));
    }

    [Fact]
    public void CsvHasBomQuotingAndUnicode()
    {
        var path = Path.Combine(_dir, ReportCsv.DefaultName(new DateTime(2026, 12, 17, 15, 21, 0)));
        Assert.EndsWith("ATS Encoder report 2026-12-17 1521.csv", path);
        ReportCsv.Write([F("a, \"quoted\".mp4", JobStatus.Done, 800 * Units.MB, 200 * Units.MB, audio: 2, subs: 1), Sample[0], Sample[3]], path);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var lines = File.ReadAllText(path).Split("\r\n");
        Assert.Equal(string.Join(",", ReportCsv.Header), lines[0]);
        Assert.StartsWith("\"a, \"\"quoted\"\".mp4\",C:\\Videos,800.0,200.0,600.0,75.0,Maximum,,400.0,0.9910,10,Done,2 audio tracks, 1 subtitle kept.", lines[1].Replace("\"2 audio", "2 audio"));
        Assert.StartsWith("ছুটির দিন.mp4,", lines[2]);
        Assert.Contains(",Failed,The encoder stopped.", lines[3]);
    }

    [Fact]
    public void TargetOfAQueue()
    {
        Job J(Quality q, long? limit = null) => new() { SourcePath = "x", Quality = q, SizeLimitBytes = limit };
        Assert.Equal("high", HistoryStore.TargetOf([J(Quality.High), J(Quality.High)]));
        Assert.Equal("under 200", HistoryStore.TargetOf([J(Quality.High, 200 * Units.MB), J(Quality.Maximum, 200 * Units.MB)]));
        Assert.Equal("mixed", HistoryStore.TargetOf([J(Quality.High), J(Quality.Maximum)]));
    }
}
