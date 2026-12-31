using AtsEncoder.Core;

namespace AtsEncoder.Tests;

/// <summary>The quality loop, with a fake encoder.</summary>
public sealed class JobRunnerTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("ats-runner-").FullName;
    readonly string _source;

    public JobRunnerTests()
    {
        _source = Path.Combine(_dir, "source.mp4");
        File.WriteAllBytes(_source, new byte[1000]);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    sealed class FakeEngine : IMediaEngine
    {
        public Dictionary<Quality, long> Sizes { get; } = [];
        public HashSet<Quality> FailCheck { get; } = [];
        public List<Quality> Encoded { get; } = [];
        public List<VideoEncoder> EncodedWith { get; } = [];
        /// <summary>The graphics chip stops with an error (a driver problem).</summary>
        public bool ChipErrors { get; set; }
        /// <summary>Copies made on the graphics chip fail the quality check.</summary>
        public bool ChipFailsCheck { get; set; }
        readonly Dictionary<string, VideoEncoder> _writtenWith = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Chunks each call finishes (and records) before <see cref="DuringEncode"/> runs.</summary>
        public int ChunksPerCall { get; set; }
        /// <summary>How many finished chunks each call started with: 0 is a fresh start, more is a resume.</summary>
        public List<int> StartedWithChunks { get; } = [];
        public List<string> WorkDirs { get; } = [];
        public List<Quality> Verified { get; } = [];
        public Func<CancellationToken, Task>? DuringEncode { get; set; }
        readonly Dictionary<string, Quality> _written = new(StringComparer.OrdinalIgnoreCase);

        public ProbeInfo Probe { get; set; } = TestProbe;
        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct) => Task.FromResult(new ProbeResult(Probe, null));

        public async Task<EncodeResult> EncodeAsync(Job job, Quality q, VideoEncoder encoder, string output, ResumeState parts, Action partsChanged,
            IProgress<StageProgress>? progress, CancellationToken ct, Func<bool>? finishChunkOnStop = null)
        {
            Assert.False(File.Exists(output)); // like ffmpeg -n
            Assert.True(Directory.Exists(parts.WorkDir));
            Assert.Equal(q, parts.Quality);
            Assert.Equal(encoder, parts.Encoder);
            StartedWithChunks.Add(parts.Segments.Count);
            WorkDirs.Add(parts.WorkDir);
            for (int i = 0; i < ChunksPerCall; i++)
            {
                var name = $"seg{parts.Segments.Count:00000}.ts";
                File.WriteAllBytes(Path.Combine(parts.WorkDir, name), new byte[10]);
                parts.Segments.Add(new DoneSegment(name, 10, parts.Segments.Count + 1.0));
                partsChanged();
            }
            EncodedWith.Add(encoder);
            if (encoder == VideoEncoder.QuickSync && ChipErrors)
            {
                File.WriteAllBytes(output, [1]); // a half-written file is left behind
                return new EncodeResult(false, 0, "Error initializing the encoder");
            }
            _writtenWith[output] = encoder;
            Encoded.Add(q);
            File.WriteAllBytes(output, new byte[Sizes[q]]);
            if (DuringEncode is not null) await DuringEncode(ct);
            return new EncodeResult(true, Sizes[q], null);
        }

        public Task<VerifyResult> VerifyAsync(Job job, string output, IProgress<StageProgress>? progress, CancellationToken ct)
        {
            var q = Sizes.First(kv => kv.Value == new FileInfo(output).Length).Key;
            Verified.Add(q);
            bool chipFails = ChipFailsCheck && _writtenWith.GetValueOrDefault(output) == VideoEncoder.QuickSync;
            return Task.FromResult(FailCheck.Contains(q) || chipFails
                ? new VerifyResult(false, 0.97, "The compressed copy didn't look close enough to the original (score 0.970, needs 0.980), so it wasn't saved.")
                : new VerifyResult(true, 0.99, null));
        }

        public Task<SizeEstimate?> EstimateAsync(string path, ProbeInfo probe, VideoEncoder encoder, Func<bool> busy, IProgress<EstimateProgress>? progress, CancellationToken ct) =>
            Task.FromResult<SizeEstimate?>(null);
    }

    static readonly ProbeInfo TestProbe = new(0, "h264", 1280, 720, 30, 10, "yuv420p", 8, null, null, 0, [], [], null, 1000, null);

    Job NewJob(long? limit = null, Quality q = Quality.Maximum, SizeEstimate? est = null)
    {
        var fi = new FileInfo(_source);
        return new Job
        {
            SourcePath = _source, SourceBytes = fi.Length, SourceModifiedUtc = fi.LastWriteTimeUtc,
            Probe = TestProbe, Quality = q, SizeLimitBytes = limit, Estimate = est, Status = JobStatus.Waiting,
        };
    }

    static SizeEstimate Est(long max, long high, long bal, long small) => new(new Dictionary<Quality, long>
    {
        [Quality.Maximum] = max, [Quality.High] = high, [Quality.Balanced] = bal, [Quality.Smallest] = small,
    }, DateTime.UtcNow);

    string[] OutputFiles() => Directory.GetFiles(_dir, "*.mp4").Where(f => f != _source).Select(Path.GetFileName).Order().ToArray()!;

    async Task Run(Job job, FakeEngine engine, CancellationToken ct = default, VideoEncoder encoder = VideoEncoder.Processor, bool pausing = false) =>
        await new JobRunner(engine) { FreeSpace = _ => long.MaxValue, Encoder = () => encoder, Pausing = () => pausing }.RunAsync(job, _dir, null, ct);

    /// <summary>Runs until the fake has finished its chunks, then pauses (like the Pause button).</summary>
    async Task RunAndPause(Job job, FakeEngine e, VideoEncoder encoder = VideoEncoder.Processor)
    {
        using var cts = new CancellationTokenSource();
        e.DuringEncode = ct => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        await Run(job, e, cts.Token, encoder, pausing: true);
        e.DuringEncode = null;
    }

    [Fact]
    public async Task PauseKeepsFinishedChunksAndStartContinuesFromThem()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 }, ChunksPerCall = 2 };
        var job = NewJob(q: Quality.High);
        await RunAndPause(job, e);

        Assert.Equal(JobStatus.Paused, job.Status);
        Assert.False(job.Started); // editable and startable again
        Assert.Equal(JobRunner.MsgPaused, job.Message);
        Assert.NotNull(job.Resume);
        Assert.Equal(2, job.Resume.Segments.Count);
        Assert.True(File.Exists(Path.Combine(job.Resume.WorkDir, "seg00001.ts")));
        Assert.True(File.GetAttributes(job.Resume.WorkDir).HasFlag(FileAttributes.Hidden));
        Assert.Empty(OutputFiles()); // no half-made copy left

        e.ChunksPerCall = 1;
        await Run(job, e);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([0, 2], e.StartedWithChunks); // the second run went on from chunk 2
        Assert.Equal(e.WorkDirs[0], e.WorkDirs[1]);
        Assert.Null(job.Resume);
        Assert.False(Directory.Exists(e.WorkDirs[0])); // chunks deleted once the copy is saved
        Assert.Equal(["source - ats-high.mp4"], OutputFiles());
    }

    [Fact]
    public async Task PausedFileComesBackAfterARestart()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 }, ChunksPerCall = 2 };
        var job = NewJob(q: Quality.High);
        await RunAndPause(job, e);
        var queueFile = Path.Combine(_dir, "queue.json");
        QueueStore.Save([job], queueFile);

        // A new session: the queue starts empty and restores the paused file from queue.json.
        Assert.Equal(0, QueueStore.CleanupTemps(queueFile));
        Assert.True(Directory.Exists(job.Resume!.WorkDir)); // the clean-up kept the chunks
        var q = new QueueManager(e, () => new Settings());
        q.RestoreResumable(QueueStore.Load(queueFile));
        var restored = Assert.Single(q.Jobs);
        for (int i = 0; i < 100 && restored.Status != JobStatus.Paused; i++) await Task.Delay(50);
        Assert.Equal(JobStatus.Paused, restored.Status);
        Assert.Equal(Quality.High, restored.Quality);
        Assert.Equal(2, restored.Resume!.Segments.Count);
        Assert.Contains(restored, q.Startable);
    }

    [Fact]
    public async Task SavedProgressIsDroppedWhenTheOriginalChanged()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 }, ChunksPerCall = 2 };
        var job = NewJob(q: Quality.High);
        await RunAndPause(job, e);
        var queueFile = Path.Combine(_dir, "queue.json");
        QueueStore.Save([job], queueFile);
        var dir = job.Resume!.WorkDir;
        File.WriteAllBytes(_source, new byte[900]);
        var q = new QueueManager(e, () => new Settings());
        q.RestoreResumable(QueueStore.Load(queueFile));
        Assert.Empty(q.Jobs);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task CancelThrowsAwayTheChunks()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 }, ChunksPerCall = 2 };
        var job = NewJob();
        using var cts = new CancellationTokenSource();
        e.DuringEncode = ct => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        await Run(job, e, cts.Token, pausing: false);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Null(job.Resume);
        Assert.False(Directory.Exists(e.WorkDirs[0]));
        Assert.Empty(OutputFiles());
    }

    [Fact]
    public async Task ChangingTheQualityOfAPausedFileStartsItAgain()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300, [Quality.Balanced] = 250 }, ChunksPerCall = 2 };
        var job = NewJob();
        await RunAndPause(job, e);
        var oldDir = job.Resume!.WorkDir;
        job.Quality = Quality.Balanced;
        await Run(job, e);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([0, 0], e.StartedWithChunks);
        Assert.False(Directory.Exists(oldDir));
        Assert.Equal(["source - ats-balanced.mp4"], OutputFiles());
    }

    [Fact]
    public async Task ChangedOriginalStartsAgain()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 }, ChunksPerCall = 2 };
        var job = NewJob();
        await RunAndPause(job, e);
        File.WriteAllBytes(_source, new byte[1200]); // edited since the pause: the chunks no longer match it
        await Run(job, e);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([0, 0], e.StartedWithChunks);
    }

    [Fact]
    public async Task SizeModePausedOnASecondTryKeepsTheLargerCopy()
    {
        // Maximum is over the 280 limit, so try 2 runs at High; pausing there keeps the Maximum copy for later.
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300, [Quality.High] = 260 } };
        var job = NewJob(limit: 280);
        using var cts = new CancellationTokenSource();
        int calls = 0;
        e.ChunksPerCall = 1;
        e.DuringEncode = ct => { if (++calls == 2) { cts.Cancel(); ct.ThrowIfCancellationRequested(); } return Task.CompletedTask; };
        await Run(job, e, cts.Token, pausing: true);
        Assert.Equal(JobStatus.Paused, job.Status);
        Assert.Equal(Quality.High, job.Resume!.Quality);
        Assert.Equal(2, job.Resume.TryNumber);
        Assert.NotNull(job.Resume.FallbackPath);
        Assert.True(File.Exists(job.Resume.FallbackPath));

        e.DuringEncode = null;
        await Run(job, e);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([Quality.Maximum, Quality.High, Quality.High], e.Encoded); // paused High, resumed High; Maximum wasn't redone
        Assert.Equal([0, 0, 1], e.StartedWithChunks); // the resumed High went on from its saved chunk
        Assert.Equal(["source - ats-high.mp4"], OutputFiles()); // named for the quality that fit, and the Maximum copy is gone
        Assert.Equal(260, new FileInfo(job.OutputPath!).Length);
    }

    [Fact]
    public async Task GraphicsChipCompressesWhenChosen()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 } };
        var job = NewJob(q: Quality.High);
        await Run(job, e, encoder: VideoEncoder.QuickSync);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([VideoEncoder.QuickSync], e.EncodedWith);
        Assert.Equal(VideoEncoder.QuickSync, job.UsedEncoder);
        Assert.Equal(VideoEncoder.QuickSync, job.Attempts.Single().Encoder);
        Assert.Equal(["source - ats-high.mp4"], OutputFiles());
    }

    [Fact]
    public async Task GraphicsChipCopyThatFailsTheCheckIsRedoneOnTheProcessor()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 }, ChipFailsCheck = true };
        var job = NewJob(q: Quality.High);
        await Run(job, e, encoder: VideoEncoder.QuickSync);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([VideoEncoder.QuickSync, VideoEncoder.Processor], e.EncodedWith);
        Assert.Equal([Quality.High, Quality.High], e.Encoded); // same quality, not a lower one
        Assert.Equal(VideoEncoder.Processor, job.UsedEncoder);
        Assert.Equal(["source - ats-high.mp4"], OutputFiles()); // no temp files left
        Assert.Empty(job.TempPaths);
    }

    [Fact]
    public async Task GraphicsChipErrorFallsBackToTheProcessor()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 }, ChipErrors = true };
        var job = NewJob();
        await Run(job, e, encoder: VideoEncoder.QuickSync);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([VideoEncoder.QuickSync, VideoEncoder.Processor], e.EncodedWith);
        Assert.Equal(VideoEncoder.Processor, job.UsedEncoder);
        Assert.Equal(["source - ats-max.mp4"], OutputFiles());
    }

    [Fact]
    public async Task EstimateForTheOtherEncoderIsNotUsed()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 950 } };
        // A processor estimate says "already compressed", but the job runs on the graphics chip: that estimate is stale.
        var job = NewJob(est: Est(950, 920, 890, 860));
        await Run(job, e, encoder: VideoEncoder.QuickSync);
        Assert.Null(job.Estimate);
        Assert.Equal([VideoEncoder.QuickSync], e.EncodedWith);
    }

    [Fact]
    public async Task QualityModeOneAttemptDone()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 } };
        var job = NewJob(q: Quality.High);
        await Run(job, e);
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal([Quality.High], e.Encoded);
        Assert.Equal(["source - ats-high.mp4"], OutputFiles());
        Assert.Equal(1000, new FileInfo(_source).Length); // original untouched
    }

    [Fact]
    public async Task OwnOutputIsNeverCompressedAgain()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 } };
        var job = NewJob();
        job.Probe = TestProbe with { AtsTag = "ATS Encoder 1.0.0; quality=high" };
        job.Ticked = true;
        await Run(job, e);
        Assert.Equal(JobStatus.NotSupported, job.Status);
        Assert.True(job.IsOwnOutput);
        Assert.Contains("at High quality", job.Message);
        Assert.Empty(e.Encoded);
        Assert.Empty(OutputFiles());
    }

    [Fact]
    public async Task RenamedOutputFoundByTagOnRecheckIsSkipped()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 }, Probe = TestProbe with { AtsTag = "ATS Encoder 1.0.0; quality=max" } };
        var job = NewJob();
        job.SourceBytes = 1; // changed since it was added, so the runner probes it again
        await Run(job, e);
        Assert.True(job.IsOwnOutput);
        Assert.Equal(JobStatus.NotSupported, job.Status);
        Assert.Empty(e.Encoded);
    }

    [Fact]
    public async Task AlreadyCompressedByAnotherToolIsSkippedBeforeEncoding()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 950 } };
        var job = NewJob(est: Est(950, 920, 890, 860)); // Maximum would save about 5%
        await Run(job, e);
        Assert.Equal(JobStatus.AlreadySmall, job.Status);
        Assert.Contains("save only about 5%", job.Message);
        Assert.Empty(e.Encoded);
        Assert.Empty(OutputFiles());
    }

    [Fact]
    public async Task NotSmallerIsAlreadySmall()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 1000 } };
        var job = NewJob();
        await Run(job, e);
        Assert.Equal(JobStatus.AlreadySmall, job.Status);
        Assert.Empty(OutputFiles());
        Assert.Empty(e.Verified);
    }

    [Fact]
    public async Task SizeModeStartsFromEstimateAndStepsDown()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 600, [Quality.Balanced] = 400 } };
        var job = NewJob(limit: 500, est: Est(700, 450, 400, 300)); // 450 <= 475, so start at High
        await Run(job, e);
        Assert.Equal([Quality.High, Quality.Balanced], e.Encoded);
        Assert.Equal([Quality.Balanced], e.Verified); // the over-limit attempt is not checked
        Assert.Equal(JobStatus.Done, job.Status);
        Assert.Equal(["source - ats-balanced.mp4"], OutputFiles());
    }

    [Fact]
    public async Task OverLimitEvenAtSmallest()
    {
        var e = new FakeEngine { Sizes = { [Quality.Balanced] = 700, [Quality.Smallest] = 600 } };
        var job = NewJob(limit: 500, est: Est(900, 800, 470, 460));
        await Run(job, e);
        Assert.Equal(JobStatus.OverSizeLimit, job.Status);
        Assert.Contains("even with Smallest file", job.Message);
        Assert.Equal(["source - ats-smallest.mp4"], OutputFiles());
    }

    [Fact]
    public async Task SmallerFailsCheckFallsBackToLarger()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 700, [Quality.High] = 450 }, FailCheck = { Quality.High } };
        var job = NewJob(limit: 500, est: Est(400, 350, 300, 250));
        await Run(job, e);
        Assert.Equal(JobStatus.OverSizeLimit, job.Status);
        Assert.StartsWith("Saved at Maximum", job.Message);
        Assert.Equal([Quality.High, Quality.Maximum], e.Verified);
        Assert.Equal(["source - ats-max.mp4"], OutputFiles());
        Assert.Equal(700, new FileInfo(Path.Combine(_dir, "source - ats-max.mp4")).Length);
    }

    [Fact]
    public async Task FallbackAlsoFailsIsFailed()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 700, [Quality.High] = 450 }, FailCheck = { Quality.High, Quality.Maximum } };
        var job = NewJob(limit: 500, est: Est(400, 350, 300, 250));
        await Run(job, e);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Empty(OutputFiles());
        Assert.Empty(Directory.GetFiles(_dir, "*.part.mp4"));
    }

    [Fact]
    public async Task QualityFailureWithoutFallback()
    {
        var e = new FakeEngine { Sizes = { [Quality.Balanced] = 300 }, FailCheck = { Quality.Balanced } };
        var job = NewJob(q: Quality.Balanced);
        await Run(job, e);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.EndsWith("Try Maximum.", job.Message);
        Assert.Empty(OutputFiles());
    }

    [Fact]
    public async Task CancelMidAttemptWithFallbackOnDisk()
    {
        using var cts = new CancellationTokenSource();
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 700, [Quality.High] = 600 } };
        e.DuringEncode = ct =>
        {
            if (e.Encoded.Count == 2) { cts.Cancel(); ct.ThrowIfCancellationRequested(); }
            return Task.CompletedTask;
        };
        var job = NewJob(limit: 500, est: Est(400, 350, 300, 250));
        await Run(job, e, cts.Token);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(JobRunner.MsgCancelled, job.Message);
        Assert.Empty(OutputFiles());
        Assert.Empty(job.TempPaths);
    }

    [Fact]
    public async Task ExistingOutputIsNotOverwritten()
    {
        var existing = Path.Combine(_dir, "source - ats-max.mp4");
        File.WriteAllText(existing, "keep me");
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 } };
        var job = NewJob();
        await Run(job, e);
        Assert.Equal("keep me", File.ReadAllText(existing));
        Assert.Equal(Path.Combine(_dir, "source - ats-max (2).mp4"), job.OutputPath);
    }

    [Fact]
    public async Task NotEnoughSpaceFails()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 } };
        var job = NewJob();
        await new JobRunner(e) { FreeSpace = _ => 10 }.RunAsync(job, _dir, null, default);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.StartsWith("Not enough space on drive", job.Message);
        Assert.Empty(e.Encoded);
    }

    [Fact]
    public async Task MissingSourceFails()
    {
        var job = NewJob();
        File.Delete(_source);
        await Run(job, new FakeEngine());
        Assert.Equal(JobStatus.Failed, job.Status);
    }

    // ---------- Audio tracks and subtitles in the queue ----------

    static readonly ProbeInfo MultiProbe = TestProbe with
    {
        Audio = [new AudioTrack(1, "aac", 2, "eng", null, true, null), new AudioTrack(2, "aac", 2, "ben", null, false, null)],
        Subtitles = [new SubtitleTrack(3, "subrip", true, "eng", null, false, false), new SubtitleTrack(4, "hdmv_pgs_subtitle", false, "eng", null, false, false)],
    };

    async Task<(QueueManager Q, Settings S, Job A, Job B)> TwoMultiTrackFiles()
    {
        var other = Path.Combine(_dir, "episode 2.mkv");
        File.WriteAllBytes(other, new byte[1000]);
        var settings = new Settings();
        var q = new QueueManager(new FakeEngine { Probe = MultiProbe }, () => settings);
        await q.AddAsync([_source, other], new AddOptions());
        for (int i = 0; i < 100 && q.Jobs.Any(j => j.Status == JobStatus.Probing); i++) await Task.Delay(20);
        return (q, settings, q.Jobs[0], q.Jobs[1]);
    }

    [Fact]
    public async Task NewRowsFollowSettingsAndPickUpChanges()
    {
        var (q, settings, a, _) = await TwoMultiTrackFiles();
        Assert.Equal([1], a.KeptTracks!.AudioIndexes);
        Assert.Equal("Only one audio track is kept. Subtitles are not kept.", a.Warning);

        settings.AudioTracks = "all";
        settings.Subtitles = "keepText";
        q.TrackSettingsChanged();
        Assert.Equal([1, 2], a.KeptPlan.Audio.Select(t => t.Index));
        Assert.Equal([3], a.KeptPlan.Subtitles.Select(t => t.Index));
        Assert.Equal("Picture subtitles can't be kept in MP4 (1 dropped).", a.Warning);
    }

    [Fact]
    public async Task OwnChoiceIgnoresSettingsAndCopiesToMatchingFiles()
    {
        var (q, settings, a, b) = await TwoMultiTrackFiles();
        Assert.Equal([b], q.MatchingTracks(a));
        var choice = new TrackChoice([2], 2, [3]);
        q.SetTracks(a, choice);
        Assert.Equal(1, q.ApplyTracksToMatching(a, choice));
        Assert.True(TrackPlanner.Same(choice, b.Tracks));

        settings.AudioTracks = "all";
        q.TrackSettingsChanged();
        Assert.Equal([2], a.KeptPlan.Audio.Select(t => t.Index)); // its own choice stays
        q.SetTracks(a, null); // Use Settings
        Assert.Equal([1, 2], a.KeptPlan.Audio.Select(t => t.Index));
    }

    [Fact]
    public async Task OwnChoiceSurvivesARestart()
    {
        var e = new FakeEngine { Sizes = { [Quality.High] = 300 }, ChunksPerCall = 2, Probe = MultiProbe };
        var job = NewJob(q: Quality.High);
        job.Probe = MultiProbe;
        job.Tracks = new TrackChoice([2], 2, []);
        await RunAndPause(job, e);
        var queueFile = Path.Combine(_dir, "queue.json");
        QueueStore.Save([job], queueFile);
        var q = new QueueManager(e, () => new Settings());
        q.RestoreResumable(QueueStore.Load(queueFile));
        var restored = Assert.Single(q.Jobs);
        for (int i = 0; i < 100 && restored.Status != JobStatus.Paused; i++) await Task.Delay(20);
        Assert.True(TrackPlanner.Same(job.Tracks, restored.Tracks));
        Assert.Equal([2], restored.KeptPlan.Audio.Select(t => t.Index));
    }

    QueueManager Listed(out Job a, out Job b, out Job c, out Job d)
    {
        var q = new QueueManager(new FakeEngine(), () => new Settings());
        foreach (var n in "abcd") q.Jobs.Add(new Job { SourcePath = Path.Combine(_dir, $"{n}.mp4") });
        (a, b, c, d) = (q.Jobs[0], q.Jobs[1], q.Jobs[2], q.Jobs[3]);
        return q;
    }

    static string Order(QueueManager q) => string.Concat(q.Jobs.Select(j => Path.GetFileNameWithoutExtension(j.SourcePath)));

    [Fact]
    public void MovingKeepsTheMovedFilesInTheirOrder()
    {
        var q = Listed(out var a, out var b, out var c, out var d);
        Assert.True(q.Move([d, b], MoveTo.Top));
        Assert.Equal("bdac", Order(q));
        Assert.False(q.CanMove([b, d], MoveTo.Top)); // already there
        Assert.True(q.Move([b], MoveTo.Bottom));
        Assert.Equal("dacb", Order(q));
        Assert.True(q.Move([a, b], MoveTo.Up)); // each passes one neighbour that isn't moving
        Assert.Equal("adbc", Order(q));
        Assert.True(q.Move([a, d], MoveTo.Down));
        Assert.Equal("badc", Order(q));
        Assert.False(q.Move([], MoveTo.Up));
    }

    [Fact]
    public void DraggingPutsFilesBeforeTheDropPoint()
    {
        var q = Listed(out var a, out var b, out var c, out var d);
        Assert.True(q.MoveBefore([a], 3));   // dropped above d
        Assert.Equal("bcad", Order(q));
        Assert.True(q.MoveBefore([b, d], 1)); // dropped above c, both together
        Assert.Equal("bdca", Order(q));
        Assert.True(q.MoveBefore([b], 4));    // dropped below the last row
        Assert.Equal("dcab", Order(q));
        Assert.False(q.MoveBefore([c], 2));   // dropped where it already is
    }

    [Fact]
    public void ClearAlreadyCompressedRemovesOnlyVideosThatWontBeCompressed()
    {
        var q = Listed(out var a, out var b, out var c, out var d);
        var big = new SizeEstimate(Qualities.All.ToDictionary(x => x, x => 950L), DateTime.UtcNow);
        a.SourceBytes = b.SourceBytes = 1000;
        a.Status = b.Status = JobStatus.Ready;
        a.Estimate = big;                                           // would save 5%: "Already compressed"
        b.Estimate = big with { Bytes = Qualities.All.ToDictionary(x => x, x => 500L) }; // worth compressing
        c.IsOwnOutput = true; c.Status = JobStatus.NotSupported;    // "Made by ATS Encoder"
        d.Status = JobStatus.AlreadySmall; d.Started = true;        // tried, and a copy wasn't smaller
        var done = new Job { SourcePath = Path.Combine(_dir, "e.mp4"), Status = JobStatus.Done, Started = true };
        var failed = new Job { SourcePath = Path.Combine(_dir, "f.mp4"), Status = JobStatus.Failed, Started = true };
        q.Jobs.Add(done); q.Jobs.Add(failed);
        Assert.Equal([a, c, d], q.AlreadyCompressedJobs);
        q.ClearAlreadyCompressed();
        Assert.Equal([b, done, failed], q.Jobs);
        Assert.Empty(q.AlreadyCompressedJobs);
    }

    [Fact]
    public async Task FilesAreCompressedInListOrder()
    {
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 } };
        var q = new QueueManager(e, () => new Settings());
        QueueSummary? summary = null;
        q.QueueFinished += s => summary = s;
        var paths = "xyz".Select(n => Path.Combine(_dir, $"{n}.mp4")).ToList();
        foreach (var p in paths) File.Copy(_source, p);
        await q.AddAsync(paths, new AddOptions());
        for (int i = 0; i < 100 && q.Jobs.Any(j => j.Status != JobStatus.Ready); i++) await Task.Delay(20);
        q.Move([q.Jobs[2]], MoveTo.Top);
        Assert.Equal("zxy", Order(q));
        q.Start();
        for (int i = 0; i < 300 && summary is null; i++) await Task.Delay(20);
        Assert.NotNull(summary);
        Assert.Equal(["z", "x", "y"], summary!.Results!.Select(r => Path.GetFileNameWithoutExtension(r.SourcePath)));
    }

    [Fact]
    public async Task QueueIsRecordedInHistoryAndTheReportMatches()
    {
        var store = new HistoryStore(Path.Combine(_dir, "history.db"));
        var e = new FakeEngine { Sizes = { [Quality.Maximum] = 300 } };
        var q = new QueueManager(e, () => new Settings()) { History = () => store };
        QueueSummary? summary = null;
        q.QueueFinished += s => summary = s;
        await q.AddAsync([_source], new AddOptions());
        for (int i = 0; i < 100 && q.Jobs[0].Status != JobStatus.Ready; i++) await Task.Delay(20);
        q.Start();
        for (int i = 0; i < 200 && summary is null; i++) await Task.Delay(20);
        Assert.True(summary is not null, string.Join("; ", q.Jobs.Select(j => $"{j.Status} {j.Message} running={q.IsRunning}")));
        var result = Assert.Single(summary!.Results!);
        Assert.Equal(JobStatus.Done, result.Status);
        Assert.Equal(300, result.BytesAfter);

        var run = Assert.Single(store.Runs());
        Assert.Equal(ReportTotals.From(summary.Results!), run.Totals);
        Assert.Equal(summary.Results, store.Files(run.Id));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
