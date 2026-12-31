using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AtsEncoder.Core;

namespace AtsEncoder.App;

/// <summary>Every recorded queue, newest first, and its files.</summary>
public partial class HistoryWindow : Window
{
    readonly HistoryStore _store;
    readonly IReportHost? _host;
    List<FileResult> _files = [];

    public HistoryWindow(HistoryStore store, bool keepHistory, IReportHost? host)
    {
        InitializeComponent();
        _store = store;
        _host = host;
        Off.Visibility = keepHistory ? Visibility.Collapsed : Visibility.Visible;
        Files.SelectedChanged += _ => UpdateButtons();
        Loaded += (_, _) => { Reload(); Search.Focus(); };
    }

    RunRow? SelectedRun => Runs.SelectedItem as RunRow;

    void Reload()
    {
        var keep = SelectedRun?.Run.Id;
        DateTime? since = DateFilter.SelectedIndex switch { 1 => DateTime.UtcNow.AddDays(-7), 2 => DateTime.UtcNow.AddDays(-30), _ => null };
        List<RunSummary> runs;
        try { runs = _store.Runs(Search.Text, since); }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not read history: {e.Message}");
            runs = [];
        }
        var rows = runs.Select(r => new RunRow(r)).ToList();
        Runs.ItemsSource = rows;
        bool filtered = !string.IsNullOrWhiteSpace(Search.Text) || since is not null;
        Empty.Text = filtered ? "No queues match." : "Finished queues will be listed here.";
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearButton.IsEnabled = rows.Count > 0 || filtered;
        Runs.SelectedItem = rows.FirstOrDefault(r => r.Run.Id == keep) ?? rows.FirstOrDefault();
        if (rows.Count == 0) ShowFiles(null);
    }

    void OnFilterChanged(object sender, RoutedEventArgs e) { if (IsLoaded) Reload(); }

    void OnRunSelected(object sender, SelectionChangedEventArgs e) => ShowFiles(SelectedRun);

    void ShowFiles(RunRow? run)
    {
        _files = run is null ? [] : _store.Files(run.Run.Id);
        // Searching shows the matching files first, so the one looked for is easy to find.
        var term = Search.Text.Trim();
        var ordered = term.Length == 0 ? _files
            : _files.OrderBy(f => f.FileName.Contains(term, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1).ToList();
        Files.Items = ordered.Select(f => new FileResultRow(f));
        FilesHeading.Text = run is null ? "Files" : $"Files in the queue of {run.Date}";
        UpdateButtons();
    }

    void UpdateButtons()
    {
        bool has = SelectedRun is not null;
        ReportButton.IsEnabled = CsvButton.IsEnabled = has;
        FolderButton.IsEnabled = has && _files.Count > 0;
    }

    void OnRunDoubleClick(object sender, MouseButtonEventArgs e) => OnOpenReport(sender, e);

    void OnOpenReport(object sender, RoutedEventArgs e)
    {
        if (SelectedRun is not { } r) return;
        new ReportWindow(_files, r.Run.StartedUtc.ToLocalTime(), r.Run.Cancelled, _host) { Owner = this }.Show();
    }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var f = Files.Selected?.Result ?? _files.FirstOrDefault(x => x.HasOutput) ?? _files.FirstOrDefault();
        if (f is null) return;
        var path = f.OutputPath is { } o && File.Exists(o) ? o : f.SourcePath;
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir)) Process.Start("explorer.exe", $"\"{dir}\"");
            else MessageBox.Show(this, "The folder no longer exists.", "ATS Encoder", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (System.ComponentModel.Win32Exception ex) { Log.Write($"Could not open Explorer: {ex.Message}"); }
    }

    void OnExport(object sender, RoutedEventArgs e)
    {
        if (SelectedRun is { } r) ReportWindow.ExportCsv(this, _files, r.Run.StartedUtc.ToLocalTime());
    }

    void OnClear(object sender, RoutedEventArgs e)
    {
        if (ConfirmClear(this) && TryClear(_store)) Reload();
    }

    public static bool ConfirmClear(Window owner) =>
        MessageBox.Show(owner, "Delete every entry in History?\n\nThis can't be undone. Your videos are not deleted.",
            "Clear history", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    public static bool TryClear(HistoryStore store)
    {
        try { store.Clear(); Log.Write("History cleared."); return true; }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Write($"Could not clear history: {e.Message}");
            return false;
        }
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();
}

public sealed class RunRow(RunSummary r)
{
    public RunSummary Run => r;
    public string Date => r.StartedUtc.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
    public string Files => r.Totals.Files.ToString(CultureInfo.CurrentCulture);
    public string Before => r.Totals.Done > 0 ? Units.Size(r.Totals.BytesBefore) : "–";
    public string After => r.Totals.Done > 0 ? Units.Size(r.Totals.BytesAfter) : "–";
    public string Saved => r.Totals.Done > 0
        ? $"{Units.Size(r.Totals.Saved)} · {Math.Round(r.Totals.SavedPercent).ToString(CultureInfo.CurrentCulture)}%" : "–";
}
