using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AtsEncoder.Core;

public enum JobStatus
{
    Ready, Waiting, Probing, Compressing, CheckingQuality,
    Done, AlreadySmall, OverSizeLimit, NotSupported, Failed, Cancelled,
    /// <summary>Stopped part-way on purpose, with its finished chunks kept (<see cref="Job.Resume"/>): Start continues it.</summary>
    Paused,
}

/// <summary>The value is the CRF used by libx264.</summary>
public enum Quality { Maximum = 17, High = 18, Balanced = 19, Smallest = 20 }

public sealed record AudioTrack(int Index, string Codec, int Channels, string? Language, string? Title, bool IsDefault, long? BitRate);

public sealed record SubtitleTrack(int Index, string Codec, bool IsText, string? Language, string? Title, bool IsDefault, bool IsForced);

/// <param name="VideoStartSec">Time stamp of the video's first frame: "the moment t" in a file is this plus t, so the
/// original and its copy are compared at the same moment.</param>
public sealed record ProbeInfo(
    int VideoStreamIndex, string VideoCodec, int Width, int Height, // displayed size, after rotation
    double AvgFps, double DurationSec, string PixFmt, int BitDepth,
    string? ColorTransfer, string? ColorPrimaries, int Rotation,
    IReadOnlyList<AudioTrack> Audio, IReadOnlyList<SubtitleTrack> Subtitles,
    string? AtsTag, long FormatBytes, long? VideoBitRate, double VideoStartSec = 0)
{
    /// <summary>The first audio track flagged default, or the first audio track if none is.</summary>
    public AudioTrack? MainAudio => Audio.FirstOrDefault(a => a.IsDefault) ?? Audio.FirstOrDefault();

    /// <summary>Best guess of the bytes taken by the video stream, used by the size estimate.</summary>
    public long VideoBytes
    {
        get
        {
            if (VideoBitRate is long br && br > 0) return (long)(br / 8.0 * DurationSec);
            long audio = Audio.Sum(a => a.BitRate is long b ? (long)(b / 8.0 * DurationSec) : 0);
            return Math.Max(FormatBytes - audio, FormatBytes / 2);
        }
    }
}

public sealed record Attempt(Quality Quality, long OutputBytes, double? Ssim, TimeSpan Took, VideoEncoder Encoder = VideoEncoder.Processor);

/// <summary>Estimated output sizes, measured with <paramref name="Encoder"/>: an estimate made for the other encoder is stale.
/// <paramref name="AudioBytes"/> is the audio counted in <paramref name="Bytes"/>, so the sizes can follow a change of
/// kept tracks without measuring again; null when not known, and then the sizes are left as they are.</summary>
public sealed record SizeEstimate(IReadOnlyDictionary<Quality, long> Bytes, DateTime MadeUtc, VideoEncoder Encoder = VideoEncoder.Processor,
    long? AudioBytes = null)
{
    /// <summary>The same estimate with <paramref name="audioBytes"/> of audio instead (plus the 1% for the container).</summary>
    public SizeEstimate WithAudio(long audioBytes) => AudioBytes is not long had || audioBytes == had ? this : this with
    {
        Bytes = Bytes.ToDictionary(kv => kv.Key, kv => Math.Max(0, kv.Value + (long)((audioBytes - had) * 1.01))),
        AudioBytes = audioBytes,
    };
}

/// <summary>Progress of a running estimate: share done, and the estimate from the samples finished so far.</summary>
public readonly record struct EstimateProgress(double Fraction, SizeEstimate? Partial);

public sealed record TrackChoice(IReadOnlyList<int> AudioIndexes, int? DefaultAudioIndex, IReadOnlyList<int> SubtitleIndexes);

/// <summary>One row of the list. All changes happen on the UI thread (see QueueManager).</summary>
public sealed class Job : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string SourcePath { get; init; }
    public long SourceBytes { get; set; }
    public DateTime SourceModifiedUtc { get; set; }

    bool _ticked = true; public bool Ticked { get => _ticked; set => Set(ref _ticked, value); }
    Quality _quality = Quality.Maximum; public Quality Quality { get => _quality; set => Set(ref _quality, value); }
    long? _limit; public long? SizeLimitBytes { get => _limit; set => Set(ref _limit, value); }
    /// <summary>The measured estimate, always for the tracks this job keeps (<see cref="KeptTracks"/>).</summary>
    SizeEstimate? _est; public SizeEstimate? Estimate { get => _est; set => Set(ref _est, ForTracks(value)); }
    bool _estFailed; public bool EstimateFailed { get => _estFailed; set => Set(ref _estFailed, value); }
    bool _estimating; public bool Estimating { get => _estimating; set => Set(ref _estimating, value); }
    /// <summary>Share of the estimate's samples done while it runs (0–1); null while queued or not running.</summary>
    double? _estFraction; public double? EstimateFraction { get => _estFraction; set => Set(ref _estFraction, value); }
    /// <summary>The estimate from the samples finished so far, shown until <see cref="Estimate"/> arrives. Never used
    /// to decide anything (skipping, starting quality).</summary>
    SizeEstimate? _provisional; public SizeEstimate? ProvisionalEstimate { get => _provisional; set => Set(ref _provisional, ForTracks(value)); }
    JobStatus _status = JobStatus.Probing; public JobStatus Status { get => _status; set => Set(ref _status, value); }
    ProbeInfo? _probe; public ProbeInfo? Probe { get => _probe; set => Set(ref _probe, value); }
    string? _message; public string? Message { get => _message; set => Set(ref _message, value); }
    string? _warning; public string? Warning { get => _warning; set => Set(ref _warning, value); }
    string? _details; public string? Details { get => _details; set => Set(ref _details, value); }
    public List<Attempt> Attempts { get; } = [];
    string? _out; public string? OutputPath { get => _out; set => Set(ref _out, value); }
    long? _outBytes; public long? OutputBytes { get => _outBytes; set => Set(ref _outBytes, value); }
    Quality? _usedQuality; public Quality? UsedQuality { get => _usedQuality; set => Set(ref _usedQuality, value); }
    VideoEncoder? _usedEncoder; public VideoEncoder? UsedEncoder { get => _usedEncoder; set => Set(ref _usedEncoder, value); }
    double? _ssim; public double? Ssim { get => _ssim; set => Set(ref _ssim, value); }
    TimeSpan _elapsed; public TimeSpan Elapsed { get => _elapsed; set => Set(ref _elapsed, value); }
    double _progress; public double Progress { get => _progress; set => Set(ref _progress, value); }
    int _try = 1; public int TryNumber { get => _try; set => Set(ref _try, value); }
    bool _isOwnOutput; public bool IsOwnOutput { get => _isOwnOutput; set => Set(ref _isOwnOutput, value); }
    /// <summary>The user's own choice of tracks for this file, or null to follow Settings.</summary>
    TrackChoice? _tracks; public TrackChoice? Tracks { get => _tracks; set => Set(ref _tracks, value); }

    /// <summary>The tracks the copy keeps: <see cref="Tracks"/>, or the Settings choice. Null until probed, which means
    /// the main audio track only. Fixed once the job starts. Setting it moves the estimates to the new audio size.</summary>
    TrackChoice? _kept;
    public TrackChoice? KeptTracks
    {
        get => _kept;
        set
        {
            if (TrackPlanner.Same(_kept, value)) return;
            _kept = value;
            Notify(nameof(KeptTracks));
            Estimate = _est;
            ProvisionalEstimate = _provisional;
        }
    }

    /// <summary>The streams that go into the copy.</summary>
    public TrackPlan KeptPlan => Probe is { } p ? TrackPlanner.Plan(p, KeptTracks) : TrackPlan.None;

    SizeEstimate? ForTracks(SizeEstimate? e) => e is null || Probe is null ? e : e.WithAudio(SizeMath.AudioBytes(Probe, KeptPlan));
    /// <summary>Saved progress of a run that hasn't finished: kept in queue.json, so it survives a restart.</summary>
    ResumeState? _resume; public ResumeState? Resume { get => _resume; set => Set(ref _resume, value); }

    /// <summary>Temporary files currently on disk for this job, recorded in queue.json for clean-up after a crash.</summary>
    public List<string> TempPaths { get; } = [];

    public bool IsSizeMode => SizeLimitBytes is not null;
    public bool IsFinished => Status is JobStatus.Done or JobStatus.AlreadySmall or JobStatus.OverSizeLimit
        or JobStatus.NotSupported or JobStatus.Failed or JobStatus.Cancelled;
    public bool IsRunning => Status is JobStatus.Compressing or JobStatus.CheckingQuality
        || (Status == JobStatus.Probing && Started);
    /// <summary>True once the queue has picked this job up. Running and finished rows are read-only.</summary>
    public bool Started { get; set; }
    public bool IsEditable => !Started && !IsFinished;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    public void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
