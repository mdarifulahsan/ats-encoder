using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AtsEncoder.Core;

namespace AtsEncoder.App;

public sealed class MainViewModel : INotifyPropertyChanged
{
    public QueueManager Queue { get; }
    public ObservableCollection<JobRow> Rows { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    IReadOnlyList<JobRow> _selected = [];
    bool _copying;

    public Preview Preview { get; }

    public MainViewModel(QueueManager queue, Preview preview)
    {
        Queue = queue;
        Preview = preview;
        Queue.Jobs.CollectionChanged += OnJobsChanged;
        Queue.PropertyChanged += (_, e) =>
        {
            Raise(nameof(IsRunning)); Raise(nameof(IsIdle)); Raise(nameof(OverallPercent)); Raise(nameof(RunText));
            Raise(nameof(CanStart)); Raise(nameof(ScanStatus)); Raise(nameof(StartLabel)); Raise(nameof(StartTip));
            Raise(nameof(PauseLabel)); Raise(nameof(CanPause));
        };
    }

    void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Move)
        {
            // Reordering moves the same row, so its selection and edits stay.
            Rows.Move(e.OldStartingIndex, e.NewStartingIndex);
            return;
        }
        if (e.Action == NotifyCollectionChangedAction.Reset) { Rows.Clear(); }
        if (e.OldItems is not null)
            foreach (Job j in e.OldItems) { var r = Rows.FirstOrDefault(x => x.Job == j); if (r is not null) Rows.Remove(r); }
        if (e.NewItems is not null)
            foreach (Job j in e.NewItems)
            {
                var row = new JobRow(j, AppSettings.Current.DefaultSizeLimit.Mb);
                row.Edited += OnRowEdited;
                j.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(Job.Ticked) && j.Ticked) Queue.EnsureEstimateQueued(j);
                    RaiseTotals();
                };
                Rows.Add(row);
            }
        RaiseTotals();
    }

    /// <summary>Selecting several rows and changing one changes them all.</summary>
    void OnRowEdited(JobRow row, RowField field)
    {
        if (!_copying && _selected.Count > 1 && _selected.Contains(row))
        {
            _copying = true;
            try { foreach (var other in _selected.Where(r => r != row)) other.CopyFrom(row, field); }
            finally { _copying = false; }
        }
        RaiseTotals();
    }

    public void SetSelection(IReadOnlyList<JobRow> rows)
    {
        _selected = rows;
        SelectedRow = rows.Count == 1 ? rows[0] : rows.LastOrDefault();
        if (SelectedRow is not null) Queue.Prioritize(SelectedRow.Job);
        Preview.Show(SelectedRow);
        Raise(nameof(CanRemove));
    }

    JobRow? _selectedRow;
    public JobRow? SelectedRow { get => _selectedRow; private set { _selectedRow = value; Raise(); Raise(nameof(HasSelection)); } }
    public bool HasSelection => SelectedRow is not null;
    public IReadOnlyList<JobRow> Selected => _selected;

    /// <summary>Remove needs a selected row that isn't the one being compressed right now.</summary>
    public bool CanRemove => _selected.Any(r => r.Job != Queue.Current);
    public bool CanClearFinished => Rows.Any(r => r.Job.IsFinished);
    public bool CanClearAlreadyCompressed => Queue.AlreadyCompressedJobs.Any();

    // ---------- Header tick box ----------

    public bool? AllTicked
    {
        get
        {
            var tickable = Rows.Where(r => r.CanTick).ToList();
            if (tickable.Count == 0) return false;
            int n = tickable.Count(r => r.Ticked);
            return n == 0 ? false : n == tickable.Count ? true : null;
        }
        set
        {
            bool v = value ?? false;
            foreach (var r in Rows.Where(r => r.CanTick)) r.Job.Ticked = v;
            RaiseTotals();
        }
    }

    // ---------- Totals and Start ----------

    IEnumerable<Job> TickedPending => Queue.Startable;

    public string TotalText
    {
        get
        {
            var jobs = TickedPending.Where(j => j.Status != JobStatus.NotSupported).ToList();
            int compressed = Rows.Count(r => r.Job.IsEditable && AlreadyCompressed.Looks(r.Job));
            var skipped = compressed == 0 ? ""
                : $" · {compressed} already compressed, will be skipped";
            if (jobs.Count == 0) return Rows.Count == 0 ? "" : "No files ticked" + skipped;
            long before = jobs.Sum(j => j.SourceBytes);
            long after = jobs.Sum(SizeMath.ForTotal);
            return $"{jobs.Count} {(jobs.Count == 1 ? "file" : "files")} · {Units.Size(before)} → about {Units.Size(after)}{skipped}";
        }
    }

    public bool HasLimitErrors => Rows.Any(r => r.Ticked && r.IsEditable && r.HasLimitError);
    public bool CanStart => !Queue.IsRunning && !HasLimitErrors && TickedPending.Any(j => j.Status != JobStatus.NotSupported);
    public bool IsRunning => Queue.IsRunning;

    /// <summary>"Resume" when every file that would go is a paused one; otherwise "Start" (which also resumes paused files).</summary>
    public string StartLabel => TickedPending.Any() && TickedPending.All(j => j.Status == JobStatus.Paused) ? "_Resume" : "_Start";
    public string StartTip => TickedPending.Any(j => j.Status == JobStatus.Paused)
        ? (StartLabel == "_Resume" ? "Continue where it stopped" : "Compress the ticked files. Paused files continue where they stopped.")
        : "Compress the ticked files";
    public string PauseLabel => Queue.IsPausing ? "Pausing…" : "_Pause";
    public bool CanPause => Queue.IsRunning && !Queue.IsPausing;
    public bool IsIdle => !Queue.IsRunning;

    /// <summary>When finished: can be changed while the queue runs; never saved.</summary>
    public IReadOnlyList<FinishActionOption> FinishChoices { get; } =
        FinishActions.Available().Select(a => new FinishActionOption(a)).ToList();
    FinishAction _finish = FinishAction.Nothing;
    public FinishAction FinishAction { get => _finish; set { _finish = value; Raise(); } }
    public double OverallPercent => Queue.OverallProgress * 100;
    public string ScanStatus => Queue.ScanStatus;

    public string RunText
    {
        get
        {
            if (!Queue.IsRunning) return "";
            var run = Rows.Select(r => r.Job).Where(j => j.Started || j.Status == JobStatus.Waiting).ToList();
            int index = Queue.Current is { } c ? run.Count(j => j.IsFinished) + 1 : run.Count(j => j.IsFinished);
            var left = Queue.TimeLeft is TimeSpan t ? $" · about {Units.Duration(t)} left" : "";
            return $"File {Math.Min(index, run.Count)} of {run.Count}{left}";
        }
    }

    string _info = "";
    public string Info { get => _info; set { _info = value; Raise(); Raise(nameof(HasInfo)); } }
    public bool HasInfo => !string.IsNullOrEmpty(Info);

    bool _whatsNew;
    public bool ShowWhatsNew { get => _whatsNew; set { _whatsNew = value; Raise(); } }
    public string WhatsNewText => $"Updated to {BuildInfo.Version} · See what's new";

    public string SaveToText => AppSettings.Current.SaveTo.Mode == "folder" && AppSettings.Current.SaveTo.Folder is string f
        ? f : "Same folder as original";

    public void RaiseSaveTo() => Raise(nameof(SaveToText));

    public void RaiseTotals()
    {
        Raise(nameof(TotalText)); Raise(nameof(CanStart)); Raise(nameof(StartLabel)); Raise(nameof(StartTip)); Raise(nameof(AllTicked)); Raise(nameof(HasLimitErrors));
        Raise(nameof(RunText)); Raise(nameof(OverallPercent)); Raise(nameof(CanRemove)); Raise(nameof(CanClearFinished)); Raise(nameof(CanClearAlreadyCompressed));
    }

    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record FinishActionOption(FinishAction Action)
{
    public string Name => Action.DisplayName();
}
