using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using AtsEncoder.Core;
using Microsoft.Win32;

namespace AtsEncoder.App;

public partial class MainWindow : Window, IReportHost
{
    readonly MainViewModel _vm;
    readonly QueueManager _queue;
    readonly FfmpegEngine _engine;
    readonly Notifier _notifier = new();
    bool _closeAfterCancel;

    public MainWindow(bool whatsNew)
    {
        InitializeComponent();
        // Fit the screen at any display scaling.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 24);
        Height = Math.Min(Height, area.Height - 24);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        var tools = Tools.Bundled();
        var engine = _engine = new FfmpegEngine(tools, BuildInfo.Version, () => AppSettings.Current.LowPriority);
        _queue = new QueueManager(engine, () => AppSettings.Current)
        {
            CurrentEncoder = () => GraphicsChip.Current,
            History = () => AppSettings.Current.KeepHistory ? History : null,
        };
        _vm = new MainViewModel(_queue, new Preview(engine)) { ShowWhatsNew = whatsNew };
        DataContext = _vm;
        // Files paused (or cut off by a crash) last time come back, ready to continue. Before anything saves the queue.
        _queue.RestoreResumable(QueueStore.Load());
        IncludeSubfolders.IsChecked = AppSettings.Current.IncludeSubfolders;

        void UpdateEmptyHint() => EmptyHint.Visibility = _queue.Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _queue.Jobs.CollectionChanged += (_, _) => UpdateEmptyHint();
        UpdateEmptyHint(); // restored files are already listed
        _queue.PropertyChanged += OnQueueChanged;
        _queue.QueueStarted += OnQueueStarted;
        _queue.QueueFinished += OnQueueFinished;
        _notifier.Clicked += BringToFront;

        if (!tools.Exist)
            _vm.Info = "The video tools (ffmpeg.exe and ffprobe.exe) are missing from the app folder. Reinstall ATS Encoder.";
        else
        {
            _ = LogFfmpegVersionAsync(engine);
            // When the test finishes with the setting on, rows estimated meanwhile are measured again for the chip.
            GraphicsChip.Changed += () => Dispatcher.BeginInvoke(_queue.EncoderChanged);
            _ = GraphicsChip.DetectAsync(engine);
        }

        // Load the preview player once the window is up, so the first Play is instant.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, _vm.Preview.WarmUp);
    }

    static async Task LogFfmpegVersionAsync(FfmpegEngine engine)
    {
        try
        {
            var line = await engine.VersionAsync(CancellationToken.None);
            if (line is null || !line.Contains($"version {BuildInfo.Ffmpeg.Version}", StringComparison.Ordinal))
                Log.Write($"Warning: bundled ffmpeg reports \"{line}\", expected version {BuildInfo.Ffmpeg.Version}.");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Log.Write($"ffmpeg -version failed: {e.Message}"); }
    }

    // ---------------- Adding ----------------

    /// <summary>Paths from the command line, the right-click menu or a second instance.</summary>
    public async void HandleRequest(LaunchRequest req, bool fromOtherInstance)
    {
        if (fromOtherInstance) BringToFront();
        if (req.IsEmpty) return;
        var quality = Qualities.FromKey(req.Quality);
        // A quality item gives quality mode; "Under 200 MB" gives size mode; "Open" uses the defaults for new rows.
        var options = new AddOptions(quality, req.SizeLimit ? true : quality is not null ? false : null, req.Start);
        await AddAsync(req.Paths, options);
    }

    async Task AddAsync(IEnumerable<string> paths, AddOptions options)
    {
        try
        {
            var r = await _queue.AddAsync(paths, options);
            var notes = new List<string>();
            if (r.Added == 0 && r.AlreadyListed == 0) notes.Add("No videos were found. ATS Encoder works with MP4, MOV, M4V and MKV files.");
            if (r.AlreadyListed > 0 && !options.Start) notes.Add(r.AlreadyListed == 1 ? "1 file was already in the list." : $"{r.AlreadyListed} files were already in the list.");
            if (r.UnreadableFolders > 0) notes.Add(r.UnreadableFolders == 1 ? "1 folder could not be read." : $"{r.UnreadableFolders} folders could not be read.");
            _vm.Info = string.Join(" ", notes);
        }
        catch (OperationCanceledException) { }
    }

    void OnAddFiles(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add videos",
            Multiselect = true,
            Filter = "Videos (*.mp4;*.mov;*.m4v;*.mkv)|*.mp4;*.mov;*.m4v;*.mkv",
        };
        if (dlg.ShowDialog(this) == true) _ = AddAsync(dlg.FileNames, new AddOptions());
    }

    void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Add a folder of videos", Multiselect = true };
        if (dlg.ShowDialog(this) == true)
            _ = AddAsync(dlg.FolderNames, new AddOptions(IncludeSubfolders: IncludeSubfolders.IsChecked == true));
    }

    void OnSubfoldersChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppSettings.Current.IncludeSubfolders = IncludeSubfolders.IsChecked == true;
        AppSettings.Save(applyMenu: false);
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            _ = AddAsync(paths, new AddOptions(IncludeSubfolders: IncludeSubfolders.IsChecked == true));
    }

    // ---------------- List ----------------

    void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.SetSelection(Grid.SelectedItems.Cast<JobRow>().ToList());

    void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Keyboard.FocusedElement is not TextBox) { OnRemove(sender, e); e.Handled = true; return; }
        // Alt+arrows arrive as a system key.
        if (e.Key == Key.System && Keyboard.Modifiers == ModifierKeys.Alt && Keyboard.FocusedElement is not (TextBox or ComboBox))
        {
            MoveTo? where = e.SystemKey switch { Key.Up => MoveTo.Up, Key.Down => MoveTo.Down, Key.Home => MoveTo.Top, Key.End => MoveTo.Bottom, _ => null };
            if (where is MoveTo w) { MoveSelected(w); e.Handled = true; }
        }
    }

    // ---------------- Order ----------------
    // The list's order is the compression order (QueueManager.Move).

    List<Job> SelectedJobs() => [.. Grid.SelectedItems.Cast<JobRow>().Select(r => r.Job)];

    void MoveSelected(MoveTo where)
    {
        var jobs = SelectedJobs();
        if (_queue.Move(jobs, where)) KeepInView(jobs, where);
    }

    void KeepInView(List<Job> jobs, MoveTo where)
    {
        var rows = _vm.Rows.Where(r => jobs.Contains(r.Job)).ToList();
        if (rows.Count == 0) return;
        Grid.ScrollIntoView(where is MoveTo.Down or MoveTo.Bottom ? rows[^1] : rows[0]);
    }

    void OnMoveItem(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<MoveTo>(tag, out var where)) MoveSelected(where);
    }

    /// <summary>A right-click on a row that isn't selected selects it first, as in File Explorer.</summary>
    void OnRowMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = RowAt(Mouse.GetPosition(Grid));
        if (row is null) { e.Handled = true; return; }
        if (!row.IsSelected) { Grid.SelectedItems.Clear(); row.IsSelected = true; }
        var jobs = SelectedJobs();
        MoveTopItem.IsEnabled = _queue.CanMove(jobs, MoveTo.Top);
        MoveUpItem.IsEnabled = _queue.CanMove(jobs, MoveTo.Up);
        MoveDownItem.IsEnabled = _queue.CanMove(jobs, MoveTo.Down);
        MoveBottomItem.IsEnabled = _queue.CanMove(jobs, MoveTo.Bottom);
    }

    DataGridRow? RowAt(Point p) =>
        (Grid.InputHitTest(p) as DependencyObject) is { } hit ? FindParent<DataGridRow>(hit) : null;

    static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    // Dragging rows. A press on a control in the row (tick box, quality, size box, links) is left to that control.
    const string RowsFormat = "ATSEncoder.Rows";
    Point? _pressAt;
    DataGridRow? _pressRow;
    bool _pressKeptSelection;

    void OnRowPress(object sender, MouseButtonEventArgs e)
    {
        _pressAt = null;
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None) return;
        if (FindParent<ButtonBase>(e.OriginalSource as DependencyObject) is not null
            || FindParent<TextBox>(e.OriginalSource as DependencyObject) is not null
            || FindParent<ComboBox>(e.OriginalSource as DependencyObject) is not null) return;
        if (FindParent<DataGridRow>(e.OriginalSource as DependencyObject) is not { } row) return;
        _pressAt = e.GetPosition(Grid);
        _pressRow = row;
        // Pressing one of several selected rows would select only it; keep them all, so they can be dragged together.
        _pressKeptSelection = row.IsSelected && Grid.SelectedItems.Count > 1;
        if (_pressKeptSelection) { e.Handled = true; Grid.Focus(); }
    }

    void OnRowRelease(object sender, MouseButtonEventArgs e)
    {
        // A plain click on one of several selected rows, without dragging: now select just that one.
        if (_pressAt is not null && _pressKeptSelection && _pressRow is { } row)
        {
            Grid.SelectedItems.Clear();
            row.IsSelected = true;
        }
        _pressAt = null;
    }

    void OnRowDrag(object sender, MouseEventArgs e)
    {
        if (_pressAt is not Point from || e.LeftButton != MouseButtonState.Pressed || _pressRow is not { } row) return;
        var p = e.GetPosition(Grid);
        if (Math.Abs(p.X - from.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(p.Y - from.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressAt = null;
        if (!row.IsSelected) { Grid.SelectedItems.Clear(); row.IsSelected = true; }
        var jobs = SelectedJobs();
        try { DragDrop.DoDragDrop(Grid, new DataObject(RowsFormat, jobs), DragDropEffects.Move); }
        finally { DropLine.Visibility = Visibility.Collapsed; }
    }

    /// <summary>Where dragged rows would go: the index they land before, and the line's height in the list.</summary>
    (int Index, double Y)? DropPoint(Point p)
    {
        var parent = (UIElement)DropLine.Parent;
        (int, double)? last = null;
        for (int i = 0; i < _vm.Rows.Count; i++)
        {
            if (Grid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow { IsVisible: true } row) continue;
            var top = row.TranslatePoint(new Point(0, 0), Grid).Y;
            var y = row.TranslatePoint(new Point(0, 0), parent).Y;
            if (p.Y < top + row.ActualHeight / 2) return (i, y);
            last = (i + 1, y + row.ActualHeight);
        }
        return last;
    }

    void OnRowDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(RowsFormat)) return; // files from Explorer: the window adds them
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        var p = e.GetPosition(Grid);
        // Near the top or bottom edge, scroll so rows out of sight can be reached.
        if (FindChild<ScrollViewer>(Grid) is { } sv)
        {
            if (p.Y < 50) sv.LineUp();
            else if (p.Y > Grid.ActualHeight - 30) sv.LineDown();
        }
        if (DropPoint(p) is not (_, double y)) { DropLine.Visibility = Visibility.Collapsed; return; }
        DropLine.Width = Grid.ActualWidth - 16;
        Canvas.SetLeft(DropLine, 8);
        Canvas.SetTop(DropLine, y - 1.5);
        DropLine.Visibility = Visibility.Visible;
    }

    void OnRowDragLeave(object sender, DragEventArgs e) => DropLine.Visibility = Visibility.Collapsed;

    void OnRowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(RowsFormat) is not List<Job> jobs) return;
        e.Handled = true;
        DropLine.Visibility = Visibility.Collapsed;
        if (DropPoint(e.GetPosition(Grid)) is (int index, _) && _queue.MoveBefore(jobs, index)) KeepInView(jobs, MoveTo.Up);
    }

    static T? FindChild<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } found) return found;
        }
        return null;
    }

    void OnRemove(object sender, RoutedEventArgs e) => _queue.Remove(_vm.Selected.Select(r => r.Job));

    void OnClearFinished(object sender, RoutedEventArgs e) => _queue.ClearFinished();

    void OnClearAlreadyCompressed(object sender, RoutedEventArgs e) => _queue.ClearAlreadyCompressed();

    void OnTracks(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not JobRow row || !row.CanChooseTracks) return;
        var job = row.Job;
        var w = new TracksWindow(job, AppSettings.Current, _queue.MatchingTracks(job).Count) { Owner = this };
        if (w.ShowDialog() != true) return;
        _queue.SetTracks(job, w.Choice);
        if (w.ApplyToMatching) _queue.ApplyTracksToMatching(job, w.Choice!);
    }

    void OnShowInFolder(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedRow is not JobRow row) return;
        var path = row.HasOutput ? row.Job.OutputPath! : row.Job.SourcePath;
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (Win32Exception ex) { Log.Write($"Could not open Explorer: {ex.Message}"); }
    }

    // ---------------- Preview ----------------

    Preview Preview => _vm.Preview;

    /// <summary>"▶ Play" in the Status column: selects the row and plays its compressed copy in the preview.</summary>
    void OnPlayOutput(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not JobRow { HasOutput: true } row) return;
        Grid.SelectedItem = row;
        Preview.Play(row, compressed: true);
    }

    /// <summary>Double-clicking a row plays or pauses it in the preview, unless the click was on one of the row's controls.</summary>
    void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not DataGridRow { DataContext: JobRow row }) return;
        if (IsOnControl(e.OriginalSource, (DependencyObject)sender)) return;
        e.Handled = true;
        Grid.SelectedItem = row;
        Preview.Show(row);
        Preview.TogglePlay();
    }

    static bool IsOnControl(object source, DependencyObject stop)
    {
        for (var d = source as DependencyObject; d is not null && d != stop; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase or ComboBox or TextBox) return true;
        return false;
    }

    void OnPreviewClick(object sender, MouseButtonEventArgs e) => Preview.TogglePlay();
    void OnPreviewPlay(object sender, RoutedEventArgs e) => Preview.TogglePlay();
    void OnPreviewMute(object sender, RoutedEventArgs e) => Preview.IsMuted = !Preview.IsMuted;

    void OnSeekDown(object sender, MouseButtonEventArgs e) => Preview.Scrubbing = true;

    void OnSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Preview.Scrubbing) Preview.Seek(e.NewValue, final: false);
    }

    void OnSeekUp(object sender, MouseButtonEventArgs e)
    {
        if (!Preview.Scrubbing) return;
        Preview.Scrubbing = false;
        Preview.Seek(SeekBar.Value, final: true);
    }

    /// <summary>Space plays or pauses the preview, unless a control that uses Space has the focus.</summary>
    void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None || !_vm.HasSelection) return;
        if (Keyboard.FocusedElement is TextBox or ComboBox or ComboBoxItem or System.Windows.Controls.Primitives.ButtonBase) return;
        e.Handled = true;
        Preview.TogglePlay();
    }

    /// <summary>The file shown in the preview, in the user's usual player. Pauses the preview first.</summary>
    void OnOpenInPlayer(object sender, RoutedEventArgs e)
    {
        if (Preview.FilePath is not string path) return;
        if (Preview.IsPlaying) Preview.TogglePlay();
        OpenInPlayer(path);
    }

    /// <summary>Opens the video in the user's default player; with no player set for the type, Windows asks which app to use.</summary>
    void OpenInPlayer(string path)
    {
        if (!File.Exists(path))
        {
            _vm.Info = $"{Path.GetFileName(path)} is no longer there. It may have been moved or deleted.";
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Win32Exception ex)
        {
            Log.Write($"Could not play {path}: {ex.Message}");
            try { Process.Start(new ProcessStartInfo("rundll32.exe", $"shell32.dll,OpenAs_RunDLL {path}") { UseShellExecute = false }); }
            catch (Win32Exception ex2) { Log.Write($"Open with failed: {ex2.Message}"); _vm.Info = "Windows couldn't find an app to play this video."; }
        }
    }

    // ---------------- Save to ----------------

    void OnSaveTo(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Current.SaveTo;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        var same = new MenuItem { Header = "Same folder as original", IsCheckable = true, IsChecked = s.Mode != "folder" };
        same.Click += (_, _) => SetSaveTo("sameAsOriginal", s.Folder);
        menu.Items.Add(same);
        if (!string.IsNullOrEmpty(s.Folder))
        {
            var folder = new MenuItem { Header = s.Folder, IsCheckable = true, IsChecked = s.Mode == "folder" };
            folder.Click += (_, _) => SetSaveTo("folder", s.Folder);
            menu.Items.Add(folder);
        }
        menu.Items.Add(new Separator());
        var choose = new MenuItem { Header = "Choose a folder…" };
        choose.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Save compressed videos to" };
            if (dlg.ShowDialog(this) == true) SetSaveTo("folder", dlg.FolderName);
        };
        menu.Items.Add(choose);
        menu.IsOpen = true;
    }

    void SetSaveTo(string mode, string? folder)
    {
        AppSettings.Current.SaveTo = new SaveToSettings { Mode = mode, Folder = folder };
        AppSettings.Save(applyMenu: false);
        _vm.RaiseSaveTo();
    }

    // ---------------- Queue ----------------

    void OnStart(object sender, RoutedEventArgs e)
    {
        var shortfalls = _queue.DiskShortfalls();
        if (shortfalls.Count > 0)
        {
            Taskbar.ProgressState = TaskbarItemProgressState.Paused;
            var lines = shortfalls.Select(s => $"Drive {s.Drive} has {Units.Size(s.Free)} free; the ticked files may need up to {Units.Size(s.Needed)}.");
            var answer = MessageBox.Show(this, string.Join("\n", lines) + "\n\nFiles that don't fit will fail and the rest will continue. Start anyway?",
                "Low disk space", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            Taskbar.ProgressState = TaskbarItemProgressState.None;
            if (answer != MessageBoxResult.Yes) return;
        }
        _queue.Start();
    }

    void OnCancel(object sender, RoutedEventArgs e) => _queue.Cancel();

    /// <summary>The details panel's picture takes what the text below leaves, between 72 and 196 high; only when
    /// even 72 doesn't leave enough does the text scroll. No picture for files that can't be read.</summary>
    void OnDetailsLayout(object? sender, EventArgs e)
    {
        if (!DetailsGrid.IsVisible) return;
        double h = 0;
        if (_vm.SelectedRow?.ShowPreview == true)
        {
            double others = 0;
            foreach (UIElement c in DetailsGrid.Children)
                if (System.Windows.Controls.Grid.GetRow(c) is 1 or 2 && c.Visibility == Visibility.Visible) others += c.DesiredSize.Height;
            double text = InfoPanel.DesiredSize.Height + 12; // all of the text (not the part showing), and its top margin
            h = Math.Clamp(DetailsGrid.ActualHeight - others - text, 72, 196);
        }
        if (Math.Abs(PreviewRow.Height.Value - h) > 0.5) PreviewRow.Height = new GridLength(h);
    }

    /// <summary>Pauses the queue; the current file keeps its finished chunks.</summary>
    void OnPause(object sender, RoutedEventArgs e) => _queue.Pause();

    void OnQueueStarted()
    {
        if (AppSettings.Current.KeepAwake) Power.KeepAwake(true);
        Taskbar.ProgressState = TaskbarItemProgressState.Normal;
        Taskbar.ProgressValue = 0;
    }

    void OnQueueChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QueueManager.OverallProgress) && _queue.IsRunning)
            Taskbar.ProgressValue = _queue.OverallProgress;
    }

    void OnQueueFinished(QueueSummary s)
    {
        Power.KeepAwake(false);
        Taskbar.ProgressState = s.Failed > 0 ? TaskbarItemProgressState.Error : TaskbarItemProgressState.None;
        if (s.Failed > 0) Taskbar.ProgressValue = 1;
        _vm.RaiseTotals();

        if (_closeAfterCancel) { Close(); return; }
        var text = SummaryText(s);
        // The report is saved (history.db, as each file finished) before it opens and before any finish action.
        if (s.Results is { Count: > 0 } results)
            new ReportWindow(results, s.StartedUtc.ToLocalTime(), s.WasCancelled, this) { Owner = this }.Show();
        if (AppSettings.Current.NotifyWhenDone && !s.WasCancelled && s.Total > 0) _notifier.Show("ATS Encoder", text);

        // The action runs once, after the whole queue; Cancel (or a pause) cancels it too.
        var action = _vm.FinishAction;
        if (FinishActions.ShouldRun(action, s))
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => RunFinishAction(action, text));
    }

    static string SummaryText(QueueSummary s)
    {
        var parts = new List<string> { s.Done == 1 ? "1 video done" : $"{s.Done} videos done" };
        if (s.Failed > 0) parts.Add($"{s.Failed} failed");
        if (s.Skipped > 0) parts.Add($"{s.Skipped} skipped");
        return string.Join(", ", parts) + (s.BytesSaved > 0 ? $" · {Units.Size(s.BytesSaved)} saved" : "");
    }

    void RunFinishAction(FinishAction action, string summary)
    {
        if (_queue.IsRunning) return; // started again meanwhile
        if (new CountdownWindow(action, summary) { Owner = this }.ShowDialog() != true)
        {
            Log.Write($"When finished: {action.DisplayName()} cancelled during the countdown");
            return;
        }
        if (_queue.IsRunning) return;
        if (action == FinishAction.Quit) { Close(); return; }
        // Save first, as on closing: the computer may not come back to this session.
        _queue.Save();
        if (!FinishActions.RunSystemAction(action))
            _vm.Info = $"Windows didn't allow \"{action.DisplayName()}\". Details are in the log.";
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_queue.IsRunning)
        {
            if (_closeAfterCancel) { e.Cancel = true; return; }
            var answer = MessageBox.Show(this,
                "Pause compressing and close?\n\nThe work done so far is kept. Next time, press Resume to continue where it stopped.",
                "ATS Encoder", MessageBoxButton.YesNo, MessageBoxImage.Question);
            e.Cancel = true;
            if (answer != MessageBoxResult.Yes) return;
            _closeAfterCancel = true;
            _queue.Pause(); // OnQueueFinished closes the window once the encoder has stopped and its chunk is saved
            return;
        }
        _queue.StopBackground();
        _queue.Save();
        Power.KeepAwake(false);
        _notifier.Dispose();
        _vm.Preview.Dispose();
    }

    // ---------------- Report and History ----------------

    static HistoryStore History => new(AppPaths.History);

    void OnHistory(object sender, RoutedEventArgs e) =>
        new HistoryWindow(History, AppSettings.Current.KeepHistory, this) { Owner = this }.Show();

    JobRow? RowFor(FileResult r) =>
        _vm.Rows.FirstOrDefault(x => string.Equals(x.Job.SourcePath, r.SourcePath, StringComparison.OrdinalIgnoreCase));

    /// <summary>Both files are still on disk: the comparison needs nothing else, so it works from History too.</summary>
    public bool CanCompare(FileResult r) => r.HasOutput && File.Exists(r.SourcePath) && r.OutputPath is { } o && File.Exists(o);

    public void Compare(FileResult r)
    {
        if (!CanCompare(r)) return;
        double start = RowFor(r) is { } row && row.Job.Probe is { } p ? p.DurationSec * 0.1 : 0;
        string label = "Compressed" + (Qualities.FromKey(r.Quality ?? "") is Quality q ? " · " + q.DisplayName() : "");
        OpenCompare(r.SourcePath, r.OutputPath!, start, label, r.Ssim);
    }

    /// <summary>"Compare" in the details panel: opens at the moment the player is at.</summary>
    void OnCompareFull(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedRow is not { HasOutput: true } row) return;
        Preview.Pause();
        var label = "Compressed" + (row.Job.UsedQuality is Quality q ? " · " + q.DisplayName() : "");
        OpenCompare(row.Job.SourcePath, row.Job.OutputPath!, Preview.CompareMoment, label, row.Job.Ssim);
    }

    void OpenCompare(string original, string copy, double start, string label, double? ssim) =>
        new CompareWindow(_engine, original, copy, start, label, ssim) { Owner = this }.Show();

    public bool CanTrySmaller(FileResult r) => RowFor(r) is { } row && QueueManager.CanTrySmaller(row.Job)
        && string.Equals(row.Job.OutputPath, r.OutputPath, StringComparison.OrdinalIgnoreCase);

    public void TrySmaller(FileResult r)
    {
        if (RowFor(r) is { } row) _queue.TrySmaller(row.Job);
    }

    // ---------------- Other windows ----------------

    void OnSettings(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow { Owner = this };
        var encoderBefore = GraphicsChip.Current;
        if (w.ShowDialog() == true)
        {
            if (GraphicsChip.Current != encoderBefore) _queue.EncoderChanged();
            _queue.TrackSettingsChanged();
            IncludeSubfolders.IsChecked = AppSettings.Current.IncludeSubfolders;
            _vm.RaiseSaveTo();
        }
    }

    void OnWhatsNew(object sender, RoutedEventArgs e)
    {
        _vm.ShowWhatsNew = false;
        new AboutWindow { Owner = this }.ShowDialog();
    }

    void OnDismissWhatsNew(object sender, RoutedEventArgs e) => _vm.ShowWhatsNew = false;
    void OnDismissInfo(object sender, RoutedEventArgs e) => _vm.Info = "";

    void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }
}

public sealed class InverseBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
