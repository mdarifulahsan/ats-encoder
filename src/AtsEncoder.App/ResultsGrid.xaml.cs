using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AtsEncoder.Core;

namespace AtsEncoder.App;

public partial class ResultsGrid : UserControl
{
    public ResultsGrid() => InitializeComponent();

    public event Action<FileResultRow?>? SelectedChanged;
    public event Action<FileResultRow>? Activated;

    public IEnumerable<FileResultRow> Items { set => List.ItemsSource = value.ToList(); }
    public FileResultRow? Selected => List.SelectedItem as FileResultRow;

    void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => SelectedChanged?.Invoke(Selected);

    void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is { } r) Activated?.Invoke(r);
    }
}

/// <summary>Display text for one file's result.</summary>
public sealed class FileResultRow(FileResult r)
{
    public FileResult Result => r;
    public string Before => Units.Size(r.BytesBefore);
    public string After => r.BytesAfter is long a && r.HasOutput ? Units.Size(a) : "–";
    public string Saved => r.Saved is long s ? $"{Units.Size(s)} · {Pct(r.SavedPercent!.Value)}" : "–";
    public string Quality => r.SizeLimitMb is int mb ? $"{r.QualityText} · under {mb} MB" : r.QualityText;
    public string Ssim => r.Ssim is double s ? s.ToString("0.000", CultureInfo.CurrentCulture) : "–";
    public string Time => r.Seconds > 0 ? Units.Duration(TimeSpan.FromSeconds(r.Seconds)) : "–";
    public string Note => string.Join(" · ", new[] { r.Status is JobStatus.Done ? null : r.Message, r.TracksNote }.Where(x => !string.IsNullOrEmpty(x)));
    public bool HasNote => Note.Length > 0;
    public string Kind => r.Status switch
    {
        JobStatus.Done => "good",
        JobStatus.OverSizeLimit or JobStatus.AlreadySmall => "warn",
        JobStatus.Failed or JobStatus.NotSupported => "bad",
        _ => "",
    };

    static string Pct(double p) => Math.Round(p).ToString(CultureInfo.CurrentCulture) + "%";
}
