using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace AtsEncoder.Core;

public sealed record AddOptions(Quality? Quality = null, bool? SizeMode = null, bool Start = false, bool? IncludeSubfolders = null);

public sealed record AddSummary(int Added, int AlreadyListed, int UnreadableFolders);

/// <summary>How a queue ended. <paramref name="Paused"/>: files stopped part-way by Pause, so the queue isn't finished.</summary>
/// <paramref name="Results"/>: every file that finished in this queue, for the report (also when history is off).
public sealed record QueueSummary(int Done, int Failed, int Skipped, int Cancelled, long BytesSaved, bool WasCancelled, int Paused = 0,
    IReadOnlyList<FileResult>? Results = null, DateTime StartedUtc = default)
{
    public int Total => Done + Failed + Skipped + Cancelled;
}

/// <summary>
/// The list and the queue. Create and use it on the UI thread: every change to a Job happens there,
/// and ffmpeg work runs in child processes that are awaited.
/// </summary>
public sealed class QueueManager : INotifyPropertyChanged
{
    readonly IMediaEngine _engine;
    readonly Func<Settings> _settings;
    readonly JobRunner _runner;
    readonly Dictionary<string, (long Bytes, DateTime Modified, SizeEstimate Estimate)> _estimateCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<Guid, Task<SizeEstimate?>> _estimating = [];
    readonly List<Job> _probeQueue = [];
    readonly List<Job> _estimateQueue = [];
    bool _probing, _estimatingLoop;
    CancellationTokenSource? _queueCts;
    CancellationTokenSource _backgroundCts = new();
    Job? _current;

    /// <summary>In list order, which is also the order files are compressed in.</summary>
    public ObservableCollection<Job> Jobs { get; } = [];

    public QueueManager(IMediaEngine engine, Func<Settings> settings)
    {
        _engine = engine;
        _settings = settings;
        _runner = new JobRunner(engine)
        {
            EnsureEstimate = GetEstimateAsync, TempPathsChanged = Save, Encoder = () => CurrentEncoder(), Pausing = () => _pausing,
            ResolveTracks = ResolveTracks,
        };
    }

    /// <summary>Where each queue is recorded, or null when history is turned off. Asked when a queue starts.</summary>
    public Func<HistoryStore?> History { get; set; } = () => null;

    /// <summary>The encoder for new estimates and jobs. The app sets it from the setting and the graphics-chip test.</summary>
    public Func<VideoEncoder> CurrentEncoder { get; set; } = () => VideoEncoder.Processor;

    /// <summary>After the encoder setting changes: estimates made with the other encoder no longer apply, so rows
    /// that haven't started are measured again. A row skipped as already compressed is ticked again first, and the new
    /// estimate decides afresh.</summary>
    public void EncoderChanged()
    {
        var encoder = CurrentEncoder();
        foreach (var job in Jobs)
        {
            if (job.Started || job.IsOwnOutput || job.Probe is null || job.Estimate is null || job.Estimate.Encoder == encoder) continue;
            if (job.IsEditable && AlreadyCompressed.Looks(job)) job.Ticked = true;
            job.Estimate = null;
            job.EstimateFailed = false;
            QueueEstimate(job);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? QueueStarted;
    public event Action<QueueSummary>? QueueFinished;

    bool _isRunning; public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }
    double _overall; public double OverallProgress { get => _overall; private set => Set(ref _overall, value); }
    TimeSpan? _left; public TimeSpan? TimeLeft { get => _left; private set => Set(ref _left, value); }
    string _scanStatus = ""; public string ScanStatus { get => _scanStatus; private set => Set(ref _scanStatus, value); }
    public Job? Current => _current;

    // ---------------- Adding ----------------

    public async Task<AddSummary> AddAsync(IEnumerable<string> paths, AddOptions options, CancellationToken ct = default)
    {
        var s = _settings();
        bool sub = options.IncludeSubfolders ?? s.IncludeSubfolders;
        var list = paths.ToList();
        ScanStatus = "Looking for videos…";
        ScanResult scan;
        try { scan = await Task.Run(() => Scanner.Scan(list, sub, ct), ct); }
        finally { ScanStatus = ""; }

        var existing = Jobs.ToDictionary(j => j.SourcePath, StringComparer.OrdinalIgnoreCase);
        int added = 0, dup = 0;
        var newJobs = new List<Job>();
        var toStart = new List<Job>();
        foreach (var path in scan.Files)
        {
            if (existing.TryGetValue(path, out var listed))
            {
                dup++;
                // A right-click choice on a file already in the list applies to that row, if it hasn't run yet.
                if (options.Start && listed.IsEditable && listed.Status != JobStatus.NotSupported && !listed.IsOwnOutput
                    && !AlreadyCompressed.Looks(listed)) // already compressed: locked
                {
                    if (options.Quality is Quality oq) listed.Quality = oq;
                    if (options.SizeMode == true) listed.SizeLimitBytes = s.DefaultSizeLimit.Mb * Units.MB;
                    else if (options.SizeMode == false) listed.SizeLimitBytes = null;
                    listed.Ticked = true;
                    toStart.Add(listed);
                }
                continue;
            }
            var fi = new FileInfo(path);
            if (!fi.Exists) continue;
            var job = new Job { SourcePath = path, SourceBytes = fi.Length, SourceModifiedUtc = fi.LastWriteTimeUtc, Status = JobStatus.Probing };
            job.Quality = options.Quality ?? s.DefaultQualityValue;
            bool sizeMode = options.SizeMode ?? (options.Quality is null && s.DefaultSizeLimit.Enabled);
            if (sizeMode) job.SizeLimitBytes = s.DefaultSizeLimit.Mb * Units.MB;
            // Whether it's one of our outputs is decided after the probe, from the tag inside the file (not its name).
            existing[path] = job;
            Jobs.Add(job);
            newJobs.Add(job);
            added++;
        }
        if (added > 0) Log.Write($"Added {added} file(s).");
        _probeQueue.AddRange(newJobs);
        Save();
        _ = ProbeLoopAsync();

        if (options.Start)
        {
            _startRequested.UnionWith(newJobs.Where(j => j.Ticked).Select(j => j.Id));
            foreach (var j in toStart)
            {
                _startRequested.Add(j.Id);
                if (j.Status == JobStatus.Ready) j.Status = JobStatus.Waiting;
            }
            StartQueue();
        }
        return new AddSummary(added, dup, scan.UnreadableFolders);
    }

    readonly HashSet<Guid> _startRequested = [];

    async Task ProbeLoopAsync()
    {
        if (_probing) return;
        _probing = true;
        try
        {
            while (_probeQueue.Count > 0)
            {
                var job = _probeQueue[0];
                _probeQueue.RemoveAt(0);
                if (!Jobs.Contains(job) || job.Started) continue;
                ProbeResult r;
                try { r = await _engine.ProbeAsync(job.SourcePath, _backgroundCts.Token); }
                catch (OperationCanceledException) { break; }
                catch (Exception e) { Log.Write($"Probe error for {job.SourcePath}: {e.Message}"); r = new ProbeResult(null, ProbeParser.MsgUnreadable); }
                if (job.Started) continue;
                job.Probe = r.Info;
                if (!r.Supported)
                {
                    job.Message = r.Refusal;
                    job.Ticked = false;
                    job.Status = JobStatus.NotSupported;
                    Log.Write($"Not supported: {job.SourcePath} – {r.Refusal}");
                    Save();
                    continue;
                }
                if (r.Info!.AtsTag is not null)
                {
                    // The file carries our tag, so ATS Encoder already compressed it (renamed or not): never again.
                    job.IsOwnOutput = true;
                    job.Ticked = false;
                    job.Message = OutputNamer.AlreadyEncodedMessage(job.SourcePath, r.Info.AtsTag);
                    job.Status = JobStatus.NotSupported;
                    _startRequested.Remove(job.Id);
                    Log.Write($"Already compressed by ATS Encoder ({r.Info.AtsTag}): {job.SourcePath}");
                    Save();
                    continue;
                }
                RefreshTracks(job);
                job.Status = _startRequested.Contains(job.Id) ? JobStatus.Waiting : job.Resume is { } rs ? JobStatus.Paused : JobStatus.Ready;
                if (job.Status == JobStatus.Paused)
                {
                    job.Progress = job.Resume!.DoneShare(r.Info.DurationSec) * 0.8;
                    job.Message = JobRunner.MsgPaused;
                }
                QueueEstimate(job);
                if (_startRequested.Contains(job.Id)) StartQueue();
            }
        }
        finally { _probing = false; }
    }

    // ---------------- Audio tracks and subtitles ----------------

    /// <summary>The job's own choice, or the one Settings makes for its file.</summary>
    TrackChoice ResolveTracks(Job job)
    {
        var s = _settings();
        return job.Tracks ?? TrackPlanner.FromSettings(job.Probe!, s.AudioTracks, s.Subtitles);
    }

    /// <summary>Works out the tracks a row that hasn't started keeps, and its warning. Estimates follow.</summary>
    void RefreshTracks(Job job)
    {
        if (job.Probe is null || job.Started || job.IsFinished) return;
        job.KeptTracks = ResolveTracks(job);
        job.Warning = TrackPlanner.Warning(job.Probe, job.KeptTracks);
    }

    /// <summary>After the audio or subtitle setting changes: rows that haven't started and follow Settings pick it up.</summary>
    public void TrackSettingsChanged()
    {
        foreach (var job in Jobs) if (job.Tracks is null) RefreshTracks(job);
        Save();
    }

    /// <summary>Sets one file's own choice of tracks, or null for Use Settings.</summary>
    public void SetTracks(Job job, TrackChoice? choice)
    {
        if (!job.IsEditable || job.Probe is null) return;
        job.Tracks = choice;
        RefreshTracks(job);
        Save();
    }

    /// <summary>The other ticked, not-started rows whose files have the same tracks as <paramref name="job"/>.</summary>
    public IReadOnlyList<Job> MatchingTracks(Job job)
    {
        if (job.Probe is not { } p) return [];
        var sig = TrackPlanner.Signature(p);
        return Jobs.Where(j => j != job && j.Ticked && j.IsEditable && j.Probe is { } o && !j.IsOwnOutput
            && TrackPlanner.Signature(o) == sig).ToList();
    }

    /// <summary>Copies a choice to the matching rows (episodes of a series). Returns how many changed.</summary>
    public int ApplyTracksToMatching(Job job, TrackChoice choice)
    {
        int n = 0;
        foreach (var other in MatchingTracks(job))
        {
            if (TrackPlanner.CopyTo(choice, job.Probe!, other.Probe!) is not { } c) continue;
            other.Tracks = c;
            RefreshTracks(other);
            n++;
        }
        Save();
        return n;
    }

    // ---------------- Estimates ----------------

    void QueueEstimate(Job job)
    {
        if (job.Probe is null || job.Estimate is not null) return;
        if (job.Started) return; // the encode is under way or done; a size-mode run asks for its own estimate
        if (job.IsOwnOutput) return; // our own outputs are never compressed again
        // A paused file gets one too: the size column stays useful, and changing its quality (which restarts it) needs it.
        var key = job.SourcePath;
        if (_estimateCache.TryGetValue(key, out var c) && c.Bytes == job.SourceBytes && c.Modified == job.SourceModifiedUtc
            && c.Estimate.Encoder == CurrentEncoder())
        {
            job.Estimate = c.Estimate;
            AlreadyCompressed.Apply(job);
            return;
        }
        if (!_estimateQueue.Contains(job)) _estimateQueue.Add(job);
        job.Estimating = true;
        _ = EstimateLoopAsync();
    }

    /// <summary>A row the user selects jumps to the front of the estimate queue.</summary>
    public void Prioritize(Job job)
    {
        if (_estimateQueue.Remove(job)) _estimateQueue.Insert(0, job);
    }

    /// <summary>Starts the estimate for a row that has none yet.</summary>
    public void EnsureEstimateQueued(Job job)
    {
        if (job.Estimate is null && !job.Estimating && !job.EstimateFailed && job.Probe is not null && Jobs.Contains(job)) QueueEstimate(job);
    }

    async Task EstimateLoopAsync()
    {
        if (_estimatingLoop) return;
        _estimatingLoop = true;
        try
        {
            while (_estimateQueue.Count > 0)
            {
                var job = _estimateQueue[0];
                _estimateQueue.RemoveAt(0);
                if (!Jobs.Contains(job) || job.Estimate is not null || job.Probe is null || job.Started) { job.Estimating = false; continue; }
                try { await GetEstimateAsync(job, _backgroundCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { _estimatingLoop = false; }
    }

    /// <summary>Returns the job's estimate for the current encoder, running it now if needed. Shares a run already in
    /// progress, and runs again if that one was for the other encoder (the setting changed meanwhile).</summary>
    async Task<SizeEstimate?> GetEstimateAsync(Job job, CancellationToken ct)
    {
        while (true)
        {
            if (job.Estimate is { } done && done.Encoder == CurrentEncoder()) return done;
            if (job.Probe is null) return null;
            if (!_estimating.TryGetValue(job.Id, out var t))
            {
                t = RunEstimateAsync(job);
                _estimating[job.Id] = t;
            }
            var e = await t.WaitAsync(ct);
            if (e is null || e.Encoder == CurrentEncoder()) return e;
        }
    }

    async Task<SizeEstimate?> RunEstimateAsync(Job job)
    {
        job.Estimating = true;
        _estimateQueue.Remove(job);
        var sw = Stopwatch.StartNew();
        SizeEstimate? e = null;
        job.EstimateFraction = 0;
        // Created on the UI thread, so reports arrive there. A report posted just before the end is ignored.
        var progress = new Progress<EstimateProgress>(p =>
        {
            if (!job.Estimating || job.Estimate is not null) return;
            job.EstimateFraction = p.Fraction;
            if (p.Partial is not null) job.ProvisionalEstimate = p.Partial;
        });
        try
        {
            // Busy while another file is encoding: the estimate then keeps to one thread at idle priority.
            e = await _engine.EstimateAsync(job.SourcePath, job.Probe!, CurrentEncoder(), () => IsRunning && _current != job, progress, _backgroundCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write($"Estimate error for {job.SourcePath}: {ex.Message}"); }
        finally
        {
            _estimating.Remove(job.Id);
            job.EstimateFraction = null;
            job.ProvisionalEstimate = null;
            job.Estimating = false;
        }
        if (e is not null && e.Encoder != CurrentEncoder())
        {
            // The setting changed while this ran: measure again with the encoder now in use.
            if (!job.Started && Jobs.Contains(job)) QueueEstimate(job);
        }
        else if (e is not null)
        {
            job.Estimate = e;
            job.EstimateFailed = false;
            _estimateCache[job.SourcePath] = (job.SourceBytes, job.SourceModifiedUtc, e);
            Log.Write($"Estimate for {Path.GetFileName(job.SourcePath)} ({e.Encoder.DisplayName()}) in {sw.Elapsed.TotalSeconds:0} s: " +
                      string.Join(", ", e.Bytes.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key.DisplayName()} {Units.Size(kv.Value)}")));
            if (AlreadyCompressed.Looks(job)) Log.Write($"  looks already compressed: {AlreadyCompressed.Message(job)}");
            AlreadyCompressed.Apply(job);
        }
        else if (!_backgroundCts.IsCancellationRequested) job.EstimateFailed = true;
        return e;
    }

    // ---------------- Queue ----------------

    /// <summary>Errors that stop Start: rows ticked with an invalid size are handled by the UI.</summary>
    public IEnumerable<Job> Startable => Jobs.Where(j => j.Ticked && j.IsEditable && !j.IsOwnOutput && !AlreadyCompressed.Looks(j) && j.Status is JobStatus.Ready or JobStatus.Probing or JobStatus.Waiting or JobStatus.Paused);

    /// <summary>Drives that need more free space than they have for all ticked files (warned once before starting).</summary>
    public IReadOnlyList<(string Drive, long Needed, long Free)> DiskShortfalls()
    {
        var result = new List<(string, long, long)>();
        foreach (var g in Startable.GroupBy(j => Path.GetPathRoot(OutputFolderFor(j)) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            long needed = g.Sum(j => j.SourceBytes);
            if (JobRunner.DefaultFreeSpace(g.Key) is long free && free < needed) result.Add((g.Key.TrimEnd('\\'), needed, free));
        }
        return result;
    }

    public string OutputFolderFor(Job job)
    {
        var s = _settings();
        return s.SaveTo.Mode == "folder" && !string.IsNullOrWhiteSpace(s.SaveTo.Folder)
            ? s.SaveTo.Folder! : Path.GetDirectoryName(job.SourcePath)!;
    }

    /// <summary>Marks every ticked, not-started row Waiting and runs the queue if it is idle.</summary>
    public void Start()
    {
        foreach (var j in Startable.ToList())
        {
            _startRequested.Add(j.Id);
            if (j.Status != JobStatus.Probing) j.Status = JobStatus.Waiting;
        }
        StartQueue();
    }

    List<Job> _run = [];
    readonly Stopwatch _runWatch = new();
    readonly Queue<(double T, double Seconds)> _speedSamples = new();
    double _speedBase, _lastEncoded;

    void StartQueue()
    {
        if (IsRunning) return;
        if (!Jobs.Any(j => j.Status == JobStatus.Waiting || (j.Status == JobStatus.Probing && _startRequested.Contains(j.Id)))) return;
        _ = RunQueueAsync();
    }

    async Task RunQueueAsync()
    {
        IsRunning = true;
        _queueCts = new CancellationTokenSource();
        _run = [];
        _runWatch.Restart();
        _speedSamples.Clear();
        _speedBase = _lastEncoded = 0;
        QueueStarted?.Invoke();
        Log.Write("Queue started.");
        bool cancelled = false;
        var startedUtc = DateTime.UtcNow;
        var results = new List<FileResult>();
        var history = History();
        string runId = Guid.NewGuid().ToString("N");
        bool runWritten = false;
        try
        {
            while (!_queueCts.IsCancellationRequested)
            {
                var job = Jobs.FirstOrDefault(j => j.Status == JobStatus.Waiting && !j.Started);
                if (job is null)
                {
                    // Files still being read that were asked to start: wait for their probe.
                    if (Jobs.Any(j => j.Status == JobStatus.Probing && !j.Started && _startRequested.Contains(j.Id)))
                    {
                        await Task.Delay(200);
                        continue;
                    }
                    break;
                }
                if (!_run.Contains(job)) _run.Add(job);
                foreach (var w in Jobs.Where(j => j.Status == JobStatus.Waiting && !_run.Contains(j))) _run.Add(w);
                _current = job;
                OnPropertyChanged(nameof(Current));
                _startRequested.Remove(job.Id);
                var progress = new Progress<JobProgress>(p => OnJobProgress(job, p));
                using (_jobCts = CancellationTokenSource.CreateLinkedTokenSource(_queueCts.Token))
                    await _runner.RunAsync(job, OutputFolderFor(job), progress, _jobCts.Token);
                _jobCts = null;
                if (FileResult.From(job) is { } result)
                {
                    results.Add(result);
                    if (history is not null)
                    {
                        // The run row goes in with its first file, so a queue that only paused leaves nothing behind.
                        if (!runWritten) runWritten = Record(() => history.StartRun(runId, startedUtc, HistoryStore.TargetOf(_run), _settings().SaveTo.Mode));
                        if (runWritten) Record(() => history.AddFile(runId, result));
                    }
                }
                _pausing = _pausingQueue; // "Pause this file" is over; the queue goes on to the next one
                IsPausing = _pausingQueue;
                _speedBase += _lastEncoded;
                _lastEncoded = 0;
                Save();
                UpdateOverall();
            }
        }
        finally
        {
            cancelled = _queueCts.IsCancellationRequested; // a pause too: no "queue finished" notification
            _pausing = _pausingQueue = false;
            IsPausing = false;
            _current = null;
            OnPropertyChanged(nameof(Current));
            foreach (var j in Jobs.Where(j => j.Status == JobStatus.Waiting)) j.Status = JobStatus.Ready;
            _startRequested.Clear();
            IsRunning = false;
            TimeLeft = null;
            Save();
            if (runWritten) Record(() => history!.FinishRun(runId, DateTime.UtcNow, cancelled));
        }
        var done = _run.Where(j => j.Status is JobStatus.Done or JobStatus.OverSizeLimit).ToList();
        var summary = new QueueSummary(
            done.Count,
            _run.Count(j => j.Status == JobStatus.Failed),
            _run.Count(j => j.Status is JobStatus.AlreadySmall or JobStatus.NotSupported),
            _run.Count(j => j.Status == JobStatus.Cancelled),
            done.Sum(j => j.SourceBytes - (j.OutputBytes ?? j.SourceBytes)),
            cancelled,
            _run.Count(j => j.Status == JobStatus.Paused),
            results, startedUtc);
        Log.Write($"Queue ended: {summary.Done} done, {summary.Failed} failed, {summary.Skipped} skipped, {summary.Cancelled} cancelled, " +
                  $"{summary.Paused} paused, {Units.Size(summary.BytesSaved)} saved.");
        OverallProgress = _run.Count > 0 ? 1 : 0;
        QueueFinished?.Invoke(summary);
    }

    /// <summary>History is a record, never a reason to stop compressing: a write that fails is logged and skipped.</summary>
    static bool Record(Action write)
    {
        try { write(); return true; }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Write($"Could not write to history: {e.Message}");
            return false;
        }
    }

    public void Cancel() => _queueCts?.Cancel();

    CancellationTokenSource? _jobCts;
    bool _pausing, _pausingQueue;

    bool _isPausing;
    /// <summary>A pause was asked for and ffmpeg is finishing its chunk (a few seconds on large videos).</summary>
    public bool IsPausing { get => _isPausing; private set => Set(ref _isPausing, value); }

    /// <summary>Stops the queue, keeping the current file's finished chunks: Start continues it later, also after a restart.</summary>
    public void Pause()
    {
        if (!IsRunning) return;
        _pausing = _pausingQueue = true;
        IsPausing = true;
        _queueCts?.Cancel();
    }

    /// <summary>Pauses the file being compressed and goes on with the next one. Start continues the paused file later.</summary>
    public void PauseCurrent()
    {
        if (!IsRunning || _jobCts is null) return;
        _pausing = true;
        IsPausing = true;
        _jobCts.Cancel();
    }

    /// <summary>
    /// Puts files back in the list that were paused, or cut off by a crash or power cut, in an earlier session (from
    /// queue.json). Only files whose chunks and original are still as recorded come back; the rest are cleaned up.
    /// </summary>
    public void RestoreResumable(SavedQueue? saved)
    {
        foreach (var sj in saved?.Jobs ?? [])
        {
            if (sj.Resume is not { } r) continue;
            if (Jobs.Any(j => string.Equals(j.SourcePath, sj.SourcePath, StringComparison.OrdinalIgnoreCase))) continue;
            if (!r.StillValid(sj.SourcePath))
            {
                Log.Write($"Saved progress for {sj.SourcePath} can't be used (the original or its chunks changed); deleted.");
                r.DeleteWorkDir();
                if (r.FallbackPath is not null) try { File.Delete(r.FallbackPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                continue;
            }
            var job = new Job
            {
                Id = sj.Id, SourcePath = sj.SourcePath, SourceBytes = r.SourceBytes, SourceModifiedUtc = r.SourceModifiedUtc,
                Ticked = sj.Ticked, Quality = Qualities.FromKey(sj.Quality) ?? Quality.Maximum, SizeLimitBytes = sj.SizeLimitBytes,
                Resume = r, Status = JobStatus.Probing, Tracks = sj.Tracks,
            };
            if (r.FallbackPath is not null) job.TempPaths.Add(r.FallbackPath);
            Jobs.Add(job);
            _probeQueue.Add(job);
            Log.Write($"Restored paused file {sj.SourcePath} ({r.Segments.Count} chunks, {r.DoneSeconds:0.#} s done).");
        }
        if (_probeQueue.Count > 0) { Save(); _ = ProbeLoopAsync(); }
    }

    void OnJobProgress(Job job, JobProgress p)
    {
        if (p.Stage == Stage.Encoding)
        {
            // Seconds encoded across the whole run, so a retry or the next file never looks like negative speed.
            if (p.EncodedVideoSeconds < _lastEncoded) _speedBase += _lastEncoded;
            _lastEncoded = p.EncodedVideoSeconds;
            double t = _runWatch.Elapsed.TotalSeconds;
            _speedSamples.Enqueue((t, _speedBase + _lastEncoded));
            while (_speedSamples.Count > 2 && t - _speedSamples.Peek().T > 20) _speedSamples.Dequeue();
        }
        UpdateOverall();
    }

    double? Speed()
    {
        if (_speedSamples.Count < 2) return null;
        var first = _speedSamples.Peek();
        var last = _speedSamples.Last();
        double dt = last.T - first.T;
        return dt >= 2 && last.Seconds > first.Seconds ? (last.Seconds - first.Seconds) / dt : null;
    }

    void UpdateOverall()
    {
        foreach (var w in Jobs.Where(j => j.Status == JobStatus.Waiting && !_run.Contains(j))) _run.Add(w);
        double Dur(Job j) => j.Probe?.DurationSec ?? 0;
        double total = _run.Sum(Dur);
        if (total <= 0) { OverallProgress = 0; return; }
        double doneDur = _run.Where(j => j.IsFinished).Sum(Dur) + (_current is { } c && !c.IsFinished ? c.Progress * Dur(c) : 0);
        OverallProgress = Math.Clamp(doneDur / total, 0, 1);

        if (Speed() is double speed && speed > 0)
        {
            double remaining = _run.Where(j => j.Status == JobStatus.Waiting).Sum(Dur) * 1.25;
            if (_current is { } cur && !cur.IsFinished) remaining += (1 - cur.Progress) * Dur(cur) * 1.25;
            TimeLeft = TimeSpan.FromSeconds(remaining / speed);
        }
    }

    // ---------------- Row actions ----------------

    public void Remove(IEnumerable<Job> jobs)
    {
        foreach (var j in jobs.ToList())
        {
            if (j == _current) continue;
            if (j.Resume is { } r)
            {
                // Its saved progress is no use without the row: delete the chunks and any larger copy kept from a try.
                r.DeleteWorkDir();
                if (r.FallbackPath is not null) try { File.Delete(r.FallbackPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                j.Resume = null;
            }
            Jobs.Remove(j);
            _estimateQueue.Remove(j);
            _probeQueue.Remove(j);
            _startRequested.Remove(j.Id);
        }
        Save();
    }

    public void ClearFinished() => Remove(Jobs.Where(j => j.IsFinished));

    /// <summary>Rows that won't be compressed because the video already is: the test says so ("Already compressed",
    /// before or after trying) or ATS Encoder made it ("Made by ATS Encoder").</summary>
    public IEnumerable<Job> AlreadyCompressedJobs => Jobs.Where(j => j != _current &&
        (j.Status == JobStatus.AlreadySmall || (!j.Started && (j.IsOwnOutput || AlreadyCompressed.Looks(j)))));

    public void ClearAlreadyCompressed() => Remove(AlreadyCompressedJobs);

    // ---------------- Order ----------------
    // The list's order is the compression order: the queue always takes the first waiting file from the top.

    /// <summary>Moves <paramref name="jobs"/> one step or to an end, keeping their order among themselves. Up and
    /// Down move each past one neighbour that isn't moving. Returns false if nothing moved.</summary>
    public bool Move(IEnumerable<Job> jobs, MoveTo where) => Ordered(jobs, where) is { } order && Apply(order);

    /// <summary>Whether <see cref="Move"/> would change anything: for greying out menu items.</summary>
    public bool CanMove(IEnumerable<Job> jobs, MoveTo where) => Ordered(jobs, where) is { } order && !order.SequenceEqual(Jobs);

    List<Job>? Ordered(IEnumerable<Job> jobs, MoveTo where)
    {
        var moving = jobs.Where(Jobs.Contains).ToHashSet();
        if (moving.Count == 0) return null;
        var order = Jobs.ToList();
        switch (where)
        {
            case MoveTo.Top: order = [.. order.Where(moving.Contains), .. order.Where(j => !moving.Contains(j))]; break;
            case MoveTo.Bottom: order = [.. order.Where(j => !moving.Contains(j)), .. order.Where(moving.Contains)]; break;
            case MoveTo.Up:
                for (int i = 1; i < order.Count; i++)
                    if (moving.Contains(order[i]) && !moving.Contains(order[i - 1])) (order[i - 1], order[i]) = (order[i], order[i - 1]);
                break;
            case MoveTo.Down:
                for (int i = order.Count - 2; i >= 0; i--)
                    if (moving.Contains(order[i]) && !moving.Contains(order[i + 1])) (order[i + 1], order[i]) = (order[i], order[i + 1]);
                break;
        }
        return order;
    }

    /// <summary>Moves <paramref name="jobs"/> so they sit, in their present order, just before the file now at
    /// <paramref name="index"/> (Jobs.Count puts them at the end). For dragging.</summary>
    public bool MoveBefore(IEnumerable<Job> jobs, int index)
    {
        var moving = jobs.Where(Jobs.Contains).ToHashSet();
        if (moving.Count == 0) return false;
        index = Math.Clamp(index, 0, Jobs.Count);
        var before = Jobs.Take(index).Where(j => !moving.Contains(j));
        var after = Jobs.Skip(index).Where(j => !moving.Contains(j));
        return Apply([.. before, .. Jobs.Where(moving.Contains), .. after]);
    }

    /// <summary>Rearranges <see cref="Jobs"/> into <paramref name="order"/> with Move, so the list keeps its rows
    /// (and selection) rather than removing and adding them.</summary>
    bool Apply(List<Job> order)
    {
        if (order.SequenceEqual(Jobs)) return false;
        for (int i = 0; i < order.Count; i++)
        {
            int at = Jobs.IndexOf(order[i]);
            if (at != i) Jobs.Move(at, i);
        }
        Save();
        return true;
    }

    public static bool CanTrySmaller(Job j) =>
        j.Status is JobStatus.Done or JobStatus.OverSizeLimit && j.UsedQuality is Quality q && q != Quality.Smallest;

    /// <summary>Encodes the original again with the next quality down. Never re-compresses an output.</summary>
    public void TrySmaller(Job job)
    {
        if (!CanTrySmaller(job)) return;
        var previous = job.OutputPath;
        job.Quality = job.UsedQuality!.Value.Next()!.Value;
        job.SizeLimitBytes = null;
        job.Started = false;
        job.OutputPath = null;
        job.OutputBytes = null;
        job.UsedQuality = null;
        job.Ssim = null;
        job.Progress = 0;
        job.Ticked = true;
        job.Message = previous is null ? null : $"The previous copy is kept: {Path.GetFileName(previous)}";
        job.Status = JobStatus.Waiting;
        _startRequested.Add(job.Id);
        if (job.Estimate is null) QueueEstimate(job);
        StartQueue();
    }

    /// <summary>Stops background probing and estimates (when closing).</summary>
    public void StopBackground() => _backgroundCts.Cancel();

    public void Save() => QueueStore.Save(Jobs);

    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }
    void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public enum MoveTo { Top, Up, Down, Bottom }
