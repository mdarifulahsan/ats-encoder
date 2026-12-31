using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using AtsEncoder.Core;

namespace AtsEncoder.App;

/// <summary>Choose the audio tracks and subtitles for one file.</summary>
public partial class TracksWindow : Window
{
    readonly TracksViewModel _vm;

    /// <summary>After OK: the file's own choice, or null for Use Settings.</summary>
    public TrackChoice? Choice { get; private set; }
    /// <summary>After OK: copy the choice to the other ticked files with the same tracks.</summary>
    public bool ApplyToMatching => _vm.ApplyToMatching && Choice is not null;

    public TracksWindow(Job job, Settings settings, int matching)
    {
        InitializeComponent();
        _vm = new TracksViewModel(job, settings, matching);
        DataContext = _vm;
    }

    void OnOk(object sender, RoutedEventArgs e)
    {
        Choice = _vm.Build();
        DialogResult = true;
    }

    void OnUseSettings(object sender, RoutedEventArgs e)
    {
        Choice = null;
        DialogResult = true;
    }
}

public sealed class TracksViewModel : INotifyPropertyChanged
{
    readonly Job _job;
    readonly ProbeInfo _probe;
    readonly int _matching;

    public TracksViewModel(Job job, Settings settings, int matching)
    {
        _job = job;
        _probe = job.Probe!;
        _matching = matching;
        // The ticks start from the file's own choice if it has one, else from Settings.
        var start = job.Tracks ?? TrackPlanner.FromSettings(_probe, settings.AudioTracks, settings.Subtitles);
        var plan = TrackPlanner.Plan(_probe, start);
        Audio = _probe.Audio.Select(a => new AudioRow(a, plan.Audio.Contains(a), ReferenceEquals(a, plan.DefaultAudio), this)).ToList();
        Subtitles = _probe.Subtitles.Select(s => new SubtitleRow(s, s.IsText && start.SubtitleIndexes.Contains(s.Index), this)).ToList();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string FileName => Path.GetFileName(_job.SourcePath);
    public IReadOnlyList<AudioRow> Audio { get; }
    public IReadOnlyList<SubtitleRow> Subtitles { get; }
    public bool NoAudioInFile => Audio.Count == 0;
    public bool NoSound => Audio.Count > 0 && !Audio.Any(a => a.Kept);
    public bool HasSubtitles => Subtitles.Count > 0;
    public bool HasTextSubtitles => Subtitles.Any(s => s.CanKeep);

    public bool HasMatching => _matching > 0;
    public string MatchingLabel => _matching == 1
        ? "Use the same choice for the other ticked file with these tracks"
        : $"Use the same choice for the other {_matching} ticked files with these tracks";
    public bool ApplyToMatching { get; set; } = true;

    public TrackChoice Build()
    {
        var kept = Audio.Where(a => a.Kept).ToList();
        int? first = kept.FirstOrDefault(a => a.PlaysFirst)?.Track.Index ?? kept.FirstOrDefault()?.Track.Index;
        return new TrackChoice(kept.Select(a => a.Track.Index).ToList(), first, Subtitles.Where(s => s.Kept).Select(s => s.Track.Index).ToList());
    }

    /// <summary>The row's size with the ticked tracks, from the measured sample (nothing is encoded again).</summary>
    public string EstimateText
    {
        get
        {
            if (_job.Estimate is not { } e || e.AudioBytes is null) return "";
            var adjusted = e.WithAudio(SizeMath.AudioBytes(_probe, TrackPlanner.Plan(_probe, Build())));
            var q = _job.SizeLimitBytes is long lim ? SizeMath.PickStart(adjusted, lim) : _job.Quality;
            return $"Estimated size at {q.DisplayName()}: ≈ {Units.Size(adjusted.Bytes[q])}";
        }
    }

    /// <summary>A track was ticked or unticked: "Plays first" moves to the first ticked track if its own was unticked.</summary>
    internal void Changed()
    {
        var kept = Audio.Where(a => a.Kept).ToList();
        if (kept.Count > 0 && !kept.Any(a => a.PlaysFirst)) kept[0].SetPlaysFirst(true);
        foreach (var a in Audio.Where(a => !a.Kept && a.PlaysFirst)) a.SetPlaysFirst(false);
        Raise(nameof(NoSound)); Raise(nameof(EstimateText));
    }

    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AudioRow(AudioTrack track, bool kept, bool playsFirst, TracksViewModel owner) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public AudioTrack Track => track;
    public string Label => TrackPlanner.Describe(track) + (track.IsDefault ? " · marked default" : "");

    public bool Kept
    {
        get => kept;
        set { if (kept == value) return; kept = value; Raise(); owner.Changed(); }
    }

    public bool PlaysFirst
    {
        get => playsFirst;
        set { if (playsFirst == value) return; playsFirst = value; Raise(); }
    }

    internal void SetPlaysFirst(bool v) => PlaysFirst = v;

    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SubtitleRow(SubtitleTrack track, bool kept, TracksViewModel owner) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public SubtitleTrack Track => track;
    public string Label => TrackPlanner.Describe(track);
    public bool CanKeep => track.IsText;
    public string? Note => track.IsText ? null : TrackPlanner.MsgPictureSubs + ".";
    public bool HasNote => Note is not null;

    public bool Kept
    {
        get => kept;
        set { if (kept == value || !CanKeep) return; kept = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Kept))); owner.Changed(); }
    }
}
