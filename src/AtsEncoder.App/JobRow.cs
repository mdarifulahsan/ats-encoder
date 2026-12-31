using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using AtsEncoder.Core;

namespace AtsEncoder.App;

public enum RowField { Ticked, Quality, SizeLimitOn, SizeLimitText }

/// <summary>What one row of the list shows. Edits go to the Job; display text is worked out here.</summary>
public sealed class JobRow : INotifyPropertyChanged
{
    public Job Job { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Raised when the user edits the row, so the same change can go to the other selected rows.</summary>
    public event Action<JobRow, RowField>? Edited;

    string _limitText;
    bool _limitOn;

    public JobRow(Job job, int defaultLimitMb)
    {
        Job = job;
        _limitOn = job.SizeLimitBytes is not null;
        _limitText = ((job.SizeLimitBytes ?? defaultLimitMb * Units.MB) / Units.MB).ToString(CultureInfo.InvariantCulture);
        job.PropertyChanged += (_, e) => OnJobChanged(e.PropertyName);
    }

    public static IReadOnlyList<QualityOption> QualityOptions { get; } =
        Qualities.All.Select(q => new QualityOption(q)).ToList();

    // ---------- Editable ----------

    public bool Ticked
    {
        get => Job.Ticked;
        set { if (Job.Ticked == value) return; Job.Ticked = value; Edited?.Invoke(this, RowField.Ticked); }
    }

    public QualityOption SelectedQuality
    {
        get => QualityOptions.First(o => o.Quality == Job.Quality);
        set
        {
            if (value is null || value.Quality == Job.Quality || !IsEditable) return;
            Job.Quality = value.Quality;
            Edited?.Invoke(this, RowField.Quality);
        }
    }

    public bool SizeLimitOn
    {
        get => _limitOn;
        set
        {
            if (_limitOn == value || !IsEditable) return;
            _limitOn = value;
            ApplyLimit();
            Raise(); Raise(nameof(LimitError)); Raise(nameof(HasLimitError)); Raise(nameof(CanEditLimit));
            Edited?.Invoke(this, RowField.SizeLimitOn);
        }
    }

    public string SizeLimitText
    {
        get => _limitText;
        set
        {
            if (_limitText == value || !IsEditable) return;
            _limitText = value ?? "";
            ApplyLimit();
            Raise(); Raise(nameof(LimitError)); Raise(nameof(HasLimitError));
            Edited?.Invoke(this, RowField.SizeLimitText);
        }
    }

    void ApplyLimit() =>
        Job.SizeLimitBytes = _limitOn && Units.TryParseLimitMb(_limitText, out var mb) ? mb * Units.MB : null;

    /// <summary>Copies an edit from another selected row.</summary>
    public void CopyFrom(JobRow other, RowField field)
    {
        if (!IsEditable) return;
        switch (field)
        {
            case RowField.Ticked: if (CanTick) Job.Ticked = other.Job.Ticked; break;
            case RowField.Quality: Job.Quality = other.Job.Quality; break;
            case RowField.SizeLimitOn:
                _limitOn = other._limitOn;
                if (_limitOn) _limitText = other._limitText;
                ApplyLimit(); RaiseAll(); break;
            case RowField.SizeLimitText:
                _limitText = other._limitText;
                if (other._limitOn) _limitOn = true;
                ApplyLimit(); RaiseAll(); break;
        }
    }

    public string? LimitError => _limitOn && !Units.TryParseLimitMb(_limitText, out _) ? "Enter a size in MB" : null;
    public bool HasLimitError => LimitError is not null;

    /// <summary>Running, finished, unsupported, own-output and already-compressed rows are locked.</summary>
    public bool IsEditable => Job.IsEditable && Job.Status != JobStatus.NotSupported && !Job.IsOwnOutput && !AlreadyCompressed.Looks(Job);
    /// <summary>The size box: only on an editable row with the size limit on.</summary>
    public bool CanEditLimit => IsEditable && _limitOn;
    /// <summary>Never for own outputs or videos the test says are already compressed.</summary>
    public bool CanTick => Job.Status != JobStatus.NotSupported && !Job.Started && !Job.IsOwnOutput && !AlreadyCompressed.Looks(Job);
    bool LooksCompressed => Job.Status is JobStatus.Ready or JobStatus.Waiting && AlreadyCompressed.Looks(Job);

    // ---------- Display ----------

    public string FileName => Path.GetFileName(Job.SourcePath);
    public string Folder => Path.GetDirectoryName(Job.SourcePath) ?? "";

    public string Meta
    {
        get
        {
            var p = Job.Probe;
            if (p is null) return Job.Status == JobStatus.NotSupported ? "" : "Reading…";
            var parts = new List<string> { $"{p.Width}×{p.Height}", Units.Clock(p.DurationSec) };
            if (Job.Status == JobStatus.NotSupported && Job.Message == ProbeParser.MsgHdr) parts.Add("HDR");
            if (TrackPlanner.HasChoice(p)) parts.Add(TrackPlanner.CountText(p));
            if (Job.Tracks is not null) parts.Add("Custom tracks");
            if (Job.IsOwnOutput) parts.Add("made by ATS Encoder");
            return string.Join(" · ", parts);
        }
    }

    public string SizeText => Units.Size(Job.SourceBytes);

    public bool ShowQualityPicker => !_limitOn && Job.Status != JobStatus.NotSupported;
    public bool ShowAuto => _limitOn && Job.Status != JobStatus.NotSupported;
    Quality? AutoQuality => Job.UsedQuality is Quality used && Job.IsFinished ? used
        : Job.Estimate is null ? null : SizeMath.PickStart(Job.Estimate, Job.SizeLimitBytes ?? long.MaxValue);
    public string AutoText => AutoQuality is Quality q ? $"Auto: {(q == Quality.Smallest ? "Smallest" : q.DisplayName())}" : "Auto";
    public string AutoTip => AutoQuality is Quality q
        ? (Job.IsFinished ? $"Compressed at {q.DisplayName()} to fit the size limit." : $"Starts at {q.DisplayName()}, the best quality expected to fit the size limit, and steps down only if needed.")
        : "The app picks the quality from the estimate and steps down only if needed.";
    public string QualityTip => $"CRF {Job.Quality.Crf()}. A higher CRF gives a smaller file with a little less quality.";
    public bool ShowLimit => Job.Status != JobStatus.NotSupported;

    public string EstimateText
    {
        get
        {
            if (Job.Status == JobStatus.NotSupported) return "–";
            if (_limitOn && HasLimitError) return "–";
            if (SizeMath.ForRow(Job) is long b) return "≈ " + Units.Size(b);
            if (Job.EstimateFailed) return "–";
            if (Job.Started && !Job.Estimating) return "–"; // skipped: the encode gives the real size
            if (Job.Probe is null || Job.IsOwnOutput) return "";
            // Until the samples are measured: a provisional number, replaced by the measured one when done.
            return "~ " + Units.Size(SizeMath.ProvisionalForRow(Job));
        }
    }

    /// <summary>The estimate isn't measured yet but will be: queued or running.</summary>
    bool EstimatePending => Job.Estimate is null && !Job.EstimateFailed && !Job.IsOwnOutput && Job.Probe is not null
        && Job.Status != JobStatus.NotSupported && (Job.Estimating || !Job.Started);

    /// <summary>"40%" while the samples are being measured, or null while queued.</summary>
    string? EstimatePercent => Job.EstimateFraction is double f ? Percent(f) : null;

    public string EstimateSub
    {
        get
        {
            if (_limitOn && HasLimitError) return ""; // no estimate is shown ("–") until the limit is valid
            if (EstimatePending && SizeMath.ForRow(Job) is null)
            {
                var kind = Job.ProvisionalEstimate is null ? "rough guess" : "first samples";
                return EstimatePercent is string pct ? $"{kind} · measuring {pct}" : $"{kind} · waiting to measure";
            }
            if (Job.Status == JobStatus.NotSupported || SizeMath.ForRow(Job) is not long b) return "";
            if (Job.SizeLimitBytes is long lim)
            {
                var start = SizeMath.PickStart(Job.Estimate, lim);
                return b <= lim ? $"fits, starts at {start.DisplayName()}" : "may be over the limit";
            }
            return $"about {Percent(1 - b / (double)Job.SourceBytes)} smaller";
        }
    }

    public string StatusText => Job.Status switch
    {
        JobStatus.Ready or JobStatus.Waiting when LooksCompressed => "Already compressed",
        JobStatus.Ready => "Ready",
        JobStatus.Probing when Job.Estimating => EstimatePercent is string pct ? $"Estimating size {pct}" : "Estimating size…",
        JobStatus.Probing => Job.Started ? "Reading…" : "Reading…",
        JobStatus.Waiting => "Waiting",
        JobStatus.Compressing => $"Compressing {Percent(Job.Progress / 0.8)}",
        JobStatus.CheckingQuality => "Checking quality",
        JobStatus.Done => "Done · " + Units.Size(Job.OutputBytes ?? 0),
        JobStatus.AlreadySmall => "Already compressed",
        JobStatus.OverSizeLimit => "Over size limit · " + Units.Size(Job.OutputBytes ?? 0),
        JobStatus.NotSupported when Job.IsOwnOutput => "Made by ATS Encoder",
        JobStatus.NotSupported => "Not supported",
        JobStatus.Failed => "Failed",
        JobStatus.Cancelled => "Cancelled",
        JobStatus.Paused => $"Paused · {Percent(Job.Progress / 0.8)}",
        _ => Job.Status.ToString(),
    };

    public string StatusSub => Job.Status switch
    {
        JobStatus.Ready or JobStatus.Waiting when LooksCompressed => AlreadyCompressed.Message(Job),
        JobStatus.Compressing when Job.TryNumber > 1 => $"Try {Job.TryNumber}",
        JobStatus.Paused => "Press Resume to continue",
        JobStatus.Done or JobStatus.OverSizeLimit when Job.OutputBytes is long o =>
            $"{Percent(1 - o / (double)Job.SourceBytes)} smaller",
        JobStatus.NotSupported or JobStatus.Failed or JobStatus.AlreadySmall or JobStatus.Cancelled => Job.Message ?? "",
        JobStatus.Ready or JobStatus.Waiting when Job.Warning is not null => Job.Warning,
        _ => Job.Message ?? "",
    };

    /// <summary>The full second line, for when the column cuts it short. No tooltip when it is empty.</summary>
    public string? StatusTip => string.IsNullOrEmpty(StatusSub) ? null : StatusSub;

    public string StatusKind => Job.Status switch
    {
        JobStatus.Ready or JobStatus.Waiting when LooksCompressed => "warn",
        JobStatus.Done => "good",
        JobStatus.OverSizeLimit or JobStatus.AlreadySmall => "warn",
        JobStatus.NotSupported when Job.IsOwnOutput => "warn",
        JobStatus.Failed or JobStatus.NotSupported => "bad",
        _ => "",
    };

    public bool ShowProgress => Job.Status is JobStatus.Compressing or JobStatus.CheckingQuality or JobStatus.Paused;
    public double Progress => Job.Progress * 100;
    public string Tooltip => string.Join("\n", new[] { Job.SourcePath, Job.Message, Job.Warning, "Double-click to play. Drag to change the order." }.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>The file has more than one audio track or any subtitles: the Tracks button shows.</summary>
    public bool HasTrackChoice => TrackPlanner.HasChoice(Job.Probe) && !Job.IsOwnOutput && Job.Status != JobStatus.NotSupported;
    /// <summary>Only before the file starts.</summary>
    public bool CanChooseTracks => HasTrackChoice && IsEditable;

    /// <summary>What the copy keeps (or kept), for the details panel: "2 audio tracks, 1 subtitle kept".</summary>
    public string TracksLine => HasTrackChoice ? TrackPlanner.Summary(Job.KeptPlan) + (Job.Tracks is null ? "" : " · chosen for this file") : "";
    public bool HasOutput => Job.OutputPath is not null && File.Exists(Job.OutputPath);

    // ---------- Details panel ----------

    /// <summary>What the list doesn't show about the original: "60 fps · H.264 · AAC audio".</summary>
    public string CodecLine
    {
        get
        {
            var p = Job.Probe;
            if (p is null) return "";
            var audio = p.MainAudio is { } a ? $"{CodecName(a.Codec)} audio" + (a.Channels > 2 ? $" ({a.Channels} channels)" : "") : "no audio";
            return $"{p.AvgFps.ToString("0.##", CultureInfo.CurrentCulture)} fps · {CodecName(p.VideoCodec)} · {audio}";
        }
    }

    /// <summary>The four sizes: measured ("≈"), or while measuring, provisional ("~") and replaced when done.</summary>
    public IReadOnlyList<EstimateLine> EstimateLines
    {
        get
        {
            var e = Job.Estimate ?? (EstimatePending ? SizeMath.Provisional(Job) : null);
            if (e is null) return [];
            var mark = Job.Estimate is null ? "~ " : "≈ ";
            return Qualities.All.Select(q => new EstimateLine(
                q.DisplayName() + (!Job.IsSizeMode && q == Job.Quality ? " (chosen)" : Job.IsSizeMode && q == SizeMath.PickStart(e, Job.SizeLimitBytes!.Value) ? " (start)" : ""),
                mark + Units.Size(e.Bytes[q]))).ToList();
        }
    }

    /// <summary>Under the four sizes in the details panel: progress, and what the provisional numbers are.</summary>
    public string EstimateNote
    {
        get
        {
            if (Job.Status == JobStatus.NotSupported || Job.IsOwnOutput) return "";
            if (Job.EstimateFailed && Job.Estimate is null) return "This video couldn't be measured, so there is no size estimate.";
            if (!EstimatePending) return "";
            var what = Job.ProvisionalEstimate is null
                ? "Sizes marked ~ are a rough guess until then."
                : "Sizes marked ~ come from the first samples.";
            var state = EstimatePercent is string pct ? $"Measuring samples: {pct} done." : "Waiting to measure samples.";
            return $"{state} {what}";
        }
    }

    /// <summary>0–100 while the samples are being measured, for the progress bar in the details panel.</summary>
    public double EstimatePercentValue => (Job.EstimateFraction ?? 0) * 100;
    public bool ShowEstimateProgress => EstimatePending && Job.EstimateFraction is not null;

    /// <summary>The file could be read, so there is a picture to show and play. Not for damaged or unreadable files.</summary>
    public bool ShowPreview => Job.Probe is not null;

    public string ShowInFolderTip => HasOutput ? "Show the compressed copy in File Explorer" : "Show the original in File Explorer";

    /// <summary>The "Estimated size by quality" block has sizes, progress or a note; otherwise its heading is hidden too.</summary>
    public bool ShowEstimates => !HasStarted && (EstimateLines.Count > 0 || ShowEstimateProgress || EstimateNote.Length > 0);

    /// <summary>Compressing, checking, paused or finished with a copy: the panel shows progress or the result instead of estimates.</summary>
    bool HasStarted => ShowRun || ShowResult;

    // ---------- Details panel: while compressing or paused ----------

    public bool ShowRun => Job.Status is JobStatus.Compressing or JobStatus.CheckingQuality or JobStatus.Paused;
    public string RunHeading => StatusText;

    /// <summary>The bar under the heading: the same share as the heading's percentage (the check has its own 0–100).</summary>
    public double RunPercentValue => Job.Status == JobStatus.CheckingQuality
        ? Math.Clamp((Job.Progress - 0.8) / 0.2, 0, 1) * 100
        : Math.Clamp(Job.Progress / 0.8, 0, 1) * 100;

    /// <summary>The quality in use isn't the one the list shows, so the panel says it. The list's sizes and quality are
    /// otherwise not repeated here.</summary>
    bool Differs(Quality used) => used != (Job.IsSizeMode ? AutoQuality : Job.Quality);

    public IReadOnlyList<EstimateLine> RunLines
    {
        get
        {
            if (!ShowRun) return [];
            var lines = new List<EstimateLine>();
            var q = Job.Resume?.Quality ?? Job.Quality;
            var enc = Job.Resume?.Encoder ?? VideoEncoder.Processor;
            if (Differs(q)) lines.Add(new("Quality", q.DisplayName()));
            lines.Add(new("Compressed on", Capital(enc.DisplayName())));
            if (Job.Probe is { } p && Job.Status != JobStatus.CheckingQuality)
                lines.Add(new("Video done", $"{Units.Clock(Math.Clamp(Job.Progress / 0.8, 0, 1) * p.DurationSec)} of {Units.Clock(p.DurationSec)}"));
            return lines;
        }
    }

    // ---------- Details panel: finished with a copy ----------

    public bool ShowResult => Job.Status is JobStatus.Done or JobStatus.OverSizeLimit && Job.OutputBytes is not null;

    public IReadOnlyList<EstimateLine> ResultLines
    {
        get
        {
            if (!ShowResult) return [];
            var lines = new List<EstimateLine>();
            if (Job.UsedQuality is Quality q && Differs(q)) lines.Add(new("Quality", q.DisplayName()));
            if (Job.Ssim is double s) lines.Add(new("Quality check", $"Passed · SSIM {s.ToString("0.000", CultureInfo.CurrentCulture)}"));
            if (Job.UsedEncoder is VideoEncoder e) lines.Add(new("Compressed on", Capital(e.DisplayName())));
            if (Job.Elapsed > TimeSpan.Zero) lines.Add(new("Time taken", Units.Duration(Job.Elapsed)));
            return lines;
        }
    }

    /// <summary>The message under the panel's sections. A paused file says where Resume picks up (the heading already says "Paused").</summary>
    public string DetailsMessage => Job.Status == JobStatus.Paused && Job.Resume is { } r
        ? $"Resume continues from {Units.Clock(r.DoneSeconds)}."
        : Job.Message ?? "";

    public string SavedAs => ShowResult && Job.OutputPath is { } path ? Path.GetFileName(path) : "";

    static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    static string CodecName(string c) => c switch
    {
        "h264" => "H.264", "hevc" => "H.265", "aac" => "AAC", "mp3" => "MP3", "ac3" => "AC-3", "eac3" => "E-AC-3",
        "opus" => "Opus", "vorbis" => "Vorbis", "flac" => "FLAC", "prores" => "ProRes", "vp9" => "VP9", "av1" => "AV1",
        "mpeg4" => "MPEG-4", "mpeg2video" => "MPEG-2", "pcm_s16le" or "pcm_s24le" => "PCM",
        _ => c.ToUpperInvariant(),
    };

    static string Percent(double share) => Math.Round(Math.Clamp(share, 0, 1) * 100).ToString(CultureInfo.CurrentCulture) + "%";

    void OnJobChanged(string? name)
    {
        switch (name)
        {
            case nameof(Job.Progress):
                Raise(nameof(Progress)); Raise(nameof(StatusText)); Raise(nameof(RunHeading)); Raise(nameof(RunPercentValue)); Raise(nameof(RunLines));
                break;
            case nameof(Job.Ticked): Raise(nameof(Ticked)); break;
            // A new choice can change whether the video is worth compressing, so the status and tick box can change too.
            case nameof(Job.Quality): AlreadyCompressed.Apply(Job); RaiseAll(); break;
            case nameof(Job.SizeLimitBytes):
                AlreadyCompressed.Apply(Job);
                if (Job.SizeLimitBytes is long l && !_limitOn) { _limitOn = true; _limitText = (l / Units.MB).ToString(CultureInfo.InvariantCulture); RaiseAll(); }
                else if (Job.SizeLimitBytes is null && _limitOn && !HasLimitError) { _limitOn = false; RaiseAll(); }
                else
                {
                    // Not RaiseAll: the size box is being typed in, and re-reading its text would move the caret.
                    RaiseEstimates();
                    foreach (var n in new[] { nameof(StatusText), nameof(StatusSub), nameof(StatusTip), nameof(StatusKind), nameof(CanTick),
                                 nameof(IsEditable), nameof(CanEditLimit) }) Raise(n);
                }
                break;
            default: RaiseAll(); break;
        }
    }

    void RaiseEstimates()
    {
        foreach (var n in new[] { nameof(EstimateText), nameof(EstimateSub), nameof(AutoText), nameof(AutoTip), nameof(EstimateLines), nameof(ShowEstimates) }) Raise(n);
    }

    void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record QualityOption(Quality Quality)
{
    public string Name => Quality.DisplayName();
    public override string ToString() => Name;
}

public sealed record EstimateLine(string Name, string Size);
