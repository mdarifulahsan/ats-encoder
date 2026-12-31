using System.Diagnostics;
using System.Text;
using System.Windows;
using AtsEncoder.Core;

namespace AtsEncoder.App;

public partial class AboutWindow : Window
{
    UpdateInfo? _update;
    readonly string _details;

    public AboutWindow()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        VersionLine.Text = BuildInfo.VersionLine;
        var notes = BuildInfo.CurrentNotes;
        WhatsNewHeading.Text = $"What's new in {BuildInfo.Version}";
        WhatsNew.ItemsSource = notes?.Items ?? ["No release notes for this build."];
        _details = SystemInfo.SupportDetails(AppPackage.IsPackaged ? "MSIX package" : "Direct download");
        Details.Text = _details;
        Copyright.Text = $"© {DateTime.Now.Year} {BuildInfo.Publisher}. All rights reserved.";
        ShowLastChecked();
        UpdateStatus.Text = UpdateChecker.IsConfigured ? ""
            : AppPackage.IsPackaged ? "Updates come from the Microsoft Store." : "Update checks aren't set up yet.";
        CheckButton.IsEnabled = UpdateChecker.IsConfigured;
    }

    void ShowLastChecked() =>
        LastChecked.Text = AppSettings.Current.LastUpdateCheckUtc is DateTime t ? $"Last checked {t.ToLocalTime():g}" : "";

    /// <summary>Checks at once, even when daily checks are off, because the user asked.</summary>
    async void OnCheck(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        UpdateStatus.Text = "Checking…";
        try
        {
            _update = await UpdateChecker.CheckAsync(CancellationToken.None);
            AppSettings.Current.LastUpdateCheckUtc = DateTime.UtcNow;
            AppSettings.Save(applyMenu: false);
            UpdateStatus.Text = _update is null ? "You have the latest version." : $"Version {_update.Version} is available.";
            DownloadButton.Visibility = _update?.Url is null ? Visibility.Collapsed : Visibility.Visible;
            ShowLastChecked();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            UpdateStatus.Text = "Couldn't check for updates. Check your internet connection and try again.";
            Log.Write($"Update check failed: {ex.Message}");
        }
        finally { CheckButton.IsEnabled = true; }
    }

    void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_update?.Url is string url && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    void OnCopy(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(_details);
        Copied.Text = "Copied. No file names or user names are included.";
    }

    void OnLogs(object sender, RoutedEventArgs e) => SettingsWindow.OpenLogFolder();

    void OnAllNotes(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        foreach (var n in BuildInfo.ReleaseNotes)
        {
            sb.AppendLine($"Version {n.Version}" + (string.IsNullOrEmpty(n.Date) ? "" : $" · {BuildInfo.FormatDate(n.Date)}"));
            foreach (var i in n.Items) sb.AppendLine("  • " + i);
            sb.AppendLine();
        }
        new TextWindow("Release notes", sb.ToString()) { Owner = this }.ShowDialog();
    }

    void OnLicences(object sender, RoutedEventArgs e)
    {
        var ff = BuildInfo.Ffmpeg;
        var sb = new StringBuilder();
        sb.AppendLine("ATS Encoder uses these components:");
        sb.AppendLine();
        sb.AppendLine($"FFmpeg {ff.Version} ({ff.Build}), with x264");
        sb.AppendLine($"Licence: {ff.License}. Source code: {ff.Source}");
        sb.AppendLine("FFmpeg runs as a separate program (ffmpeg.exe and ffprobe.exe in the app folder).");
        sb.AppendLine();
        sb.AppendLine("LibVLC 3.0.24 (VideoLAN), for the preview player");
        sb.AppendLine("Licence: LGPL-2.1-or-later. Source code: https://download.videolan.org/pub/videolan/vlc/3.0.24/");
        sb.AppendLine("LibVLC is loaded from separate DLLs in the libvlc folder of the app and can be replaced.");
        sb.AppendLine();
        sb.AppendLine("LibVLCSharp 3.10.2 (VideoLAN): LGPL-2.1-or-later. Source code: https://code.videolan.org/videolan/LibVLCSharp");
        sb.AppendLine();
        sb.AppendLine("Microsoft.Data.Sqlite (MIT), SQLitePCLRaw (Apache-2.0) and SQLite (public domain), for History.");
        sb.AppendLine();
        sb.AppendLine(".NET runtime and libraries: MIT licence. https://github.com/dotnet/runtime");
        sb.AppendLine();
        foreach (var (file, title) in new[] { ("FFmpeg-LICENSE.txt", "FFmpeg build licence"), ("LibVLC-LGPL-2.1.txt", "LibVLC and LibVLCSharp licence (GNU LGPL 2.1)") })
        {
            var path = Path.Combine(AppContext.BaseDirectory, "licenses", file);
            if (!File.Exists(path)) continue;
            sb.AppendLine($"──────── {title} ────────");
            sb.AppendLine(File.ReadAllText(path));
            sb.AppendLine();
        }
        new TextWindow("Licences and third-party notices", sb.ToString()) { Owner = this }.ShowDialog();
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();
}
