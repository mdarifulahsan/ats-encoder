using System.Diagnostics;
using System.Globalization;
using System.Windows;
using AtsEncoder.Core;
using Microsoft.Win32;

namespace AtsEncoder.App;

/// <summary>What the report can ask the main window to do for a file still in its list.</summary>
public interface IReportHost
{
    bool CanCompare(FileResult r);
    void Compare(FileResult r);
    bool CanTrySmaller(FileResult r);
    void TrySmaller(FileResult r);
}

/// <summary>The compression report: totals and one row per file. Opens when the
/// queue ends, and from History.</summary>
public partial class ReportWindow : Window
{
    readonly IReadOnlyList<FileResult> _files;
    readonly DateTime _startedLocal;
    readonly IReportHost? _host;

    public ReportWindow(IReadOnlyList<FileResult> files, DateTime startedLocal, bool stopped, IReportHost? host)
    {
        InitializeComponent();
        _files = files;
        _startedLocal = startedLocal;
        _host = host;
        var t = ReportTotals.From(files);

        Heading.Text = stopped ? "The queue was stopped" : "The queue has finished";
        SubHeading.Text = $"Started {startedLocal.ToString("d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture)}";
        FilesValue.Text = t.Done == 1 ? "1 done" : $"{t.Done} done";
        var notes = new List<string>();
        if (t.Failed > 0) notes.Add($"{t.Failed} failed");
        if (t.Skipped > 0) notes.Add($"{t.Skipped} skipped");
        if (t.Cancelled > 0) notes.Add($"{t.Cancelled} cancelled");
        FilesNote.Text = notes.Count > 0 ? string.Join(", ", notes) : $"of {t.Files}";
        SizesValue.Text = t.Done > 0 ? $"{Units.Size(t.BytesBefore)} → {Units.Size(t.BytesAfter)}" : "–";
        SavedValue.Text = t.Done > 0 ? Units.Size(t.Saved) : "–";
        SavedNote.Text = t.Done > 0 ? $"{Math.Round(t.SavedPercent).ToString(CultureInfo.CurrentCulture)}% smaller" : "";
        TimeValue.Text = Units.Duration(TimeSpan.FromSeconds(t.Seconds));

        Results.Items = files.Select(f => new FileResultRow(f));
        Results.SelectedChanged += _ => UpdateButtons();
        Results.Activated += r => { if (_host?.CanCompare(r.Result) == true) _host.Compare(r.Result); };
        UpdateButtons();
    }

    FileResult? Selected => Results.Selected?.Result;

    void UpdateButtons()
    {
        var s = Selected;
        CompareButton.IsEnabled = s is not null && _host?.CanCompare(s) == true;
        TrySmallerButton.IsEnabled = s is not null && _host?.CanTrySmaller(s) == true;
        CompareButton.Visibility = TrySmallerButton.Visibility = _host is null ? Visibility.Collapsed : Visibility.Visible;
        OpenFolderButton.IsEnabled = (s ?? _files.FirstOrDefault(f => f.HasOutput)) is not null;
    }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var f = Selected ?? _files.FirstOrDefault(x => x.HasOutput) ?? _files.FirstOrDefault();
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

    void OnCompare(object sender, RoutedEventArgs e)
    {
        if (Selected is { } s && _host?.CanCompare(s) == true) _host.Compare(s);
    }

    void OnTrySmaller(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } s || _host?.CanTrySmaller(s) != true) return;
        _host.TrySmaller(s);
        UpdateButtons();
    }

    void OnExport(object sender, RoutedEventArgs e) => ExportCsv(this, _files, _startedLocal);

    public static void ExportCsv(Window owner, IEnumerable<FileResult> files, DateTime startedLocal)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export report", Filter = "CSV file (*.csv)|*.csv", FileName = ReportCsv.DefaultName(startedLocal), AddExtension = true,
        };
        if (dlg.ShowDialog(owner) != true) return;
        try { ReportCsv.Write(files, dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, $"The report couldn't be saved: {ex.Message}", "ATS Encoder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();
}
