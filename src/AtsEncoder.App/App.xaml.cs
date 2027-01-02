using System.Windows;
using AtsEncoder.Core;

namespace AtsEncoder.App;

public partial class App : Application
{
    SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var request = LaunchRequest.Parse(e.Args);

        // A second launch (for example one per file from the classic right-click menu) hands its files to the first.
        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            if (SingleInstance.SendToFirst(request)) { Shutdown(); return; }
            Log.Write("Could not reach the running ATS Encoder; opening a new window.");
        }

        Log.Header = $"{BuildInfo.ProductName} {BuildInfo.Version} (commit {BuildInfo.Commit}), FFmpeg {BuildInfo.Ffmpeg.Version}, {SystemInfo.WindowsVersion()}";
        Log.Prune();
        Log.Write("Started.");
        QueueStore.CleanupTemps();
        QueueStore.CleanupPathFiles();
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write("Unhandled error: " + args.Exception);
            MessageBox.Show("Something went wrong. Details are in the log.\n\n" + args.Exception.Message, "ATS Encoder",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var settings = SettingsStore.Load();
        bool whatsNew = BuildInfo.ShouldShowWhatsNew(settings.LastRunVersion, BuildInfo.Version);
        settings.LastRunVersion = BuildInfo.Version;
        AppSettings.Current = settings;
        ThemeManager.Start(settings.Theme);
        AppSettings.Save(applyMenu: true); // writes menu.json and the menu at every start, in case either is missing

        var window = new MainWindow(whatsNew);
        MainWindow = window;
        window.Show();
        if (_instance.IsFirst) _instance.Listen(req => Dispatcher.BeginInvoke(() => window.HandleRequest(req, fromOtherInstance: true)));
        if (!request.IsEmpty) window.HandleRequest(request, fromOtherInstance: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_instance?.IsFirst == true) Log.Write("Closed.");
        _instance?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>The settings in use, shared by the windows.</summary>
public static class AppSettings
{
    public static Settings Current { get; set; } = new();

    public static void Save(bool applyMenu)
    {
        try { SettingsStore.Save(Current); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"Could not save settings: {e.Message}"); }
        if (!applyMenu) return;
        try
        {
            MenuFile.From(Current).Save();
            if (!AppPackage.IsPackaged) ShellMenu.Apply(Current, Environment.ProcessPath!); // the package declares its own menu
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Write($"Could not update the right-click menu: {e.Message}");
        }
    }
}
