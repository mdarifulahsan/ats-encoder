using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using AtsEncoder.Core;
using Microsoft.Win32;

namespace AtsEncoder.App;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel _vm;

    public SettingsWindow()
    {
        InitializeComponent();
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 40);
        _vm = new SettingsViewModel(AppSettings.Current.Clone());
        DataContext = _vm;
    }

    void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanSave) return;
        AppSettings.Current = _vm.Commit();
        AppSettings.Save(applyMenu: true);
        ThemeManager.Apply(AppSettings.Current.Theme);
        DialogResult = true;
    }

    void OnRestoreDefaults(object sender, RoutedEventArgs e)
    {
        var fresh = new Settings { LastRunVersion = AppSettings.Current.LastRunVersion, LastUpdateCheckUtc = AppSettings.Current.LastUpdateCheckUtc };
        DataContext = null;
        _vm.Load(fresh);
        DataContext = _vm;
    }

    void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Save compressed videos to" };
        if (dlg.ShowDialog(this) == true) _vm.SetFolder(dlg.FolderName);
    }

    void OnClearHistory(object sender, RoutedEventArgs e)
    {
        if (HistoryWindow.ConfirmClear(this) && !HistoryWindow.TryClear(new HistoryStore(AppPaths.History)))
            MessageBox.Show(this, "History couldn't be cleared. Details are in the log.", "ATS Encoder", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    void OnOpenLogs(object sender, RoutedEventArgs e) => OpenLogFolder();

    public static void OpenLogFolder()
    {
        Directory.CreateDirectory(AppPaths.Logs);
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Logs}\"") { UseShellExecute = false }); }
        catch (System.ComponentModel.Win32Exception ex) { Log.Write($"Could not open the log folder: {ex.Message}"); }
    }
}

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public Settings Settings { get; private set; } = null!;
    public List<MenuChoice> MenuChoices { get; private set; } = [];
    string _limitText = "";

    public SettingsViewModel(Settings s) => Load(s);

    public void Load(Settings s)
    {
        Settings = s;
        _limitText = s.DefaultSizeLimit.Mb.ToString(CultureInfo.InvariantCulture);
        MenuChoices = ContextMenuSettings.Order.Select(k => new MenuChoice(k, s.ContextMenu.Choices.Contains(k), s.DefaultSizeLimit.Mb)).ToList();
        foreach (var c in MenuChoices) c.PropertyChanged += (_, _) => { SyncChoices(); RaiseMenu(); };
        Raise(string.Empty);
    }

    public record QualityChoice(string Key, string Label);
    public IReadOnlyList<QualityChoice> QualityChoices { get; } = Qualities.All
        .Select(q => new QualityChoice(q.Key(), $"{q.DisplayName()} (about {Math.Round(q.TypicalSaving() * 100)}% smaller)")).ToList();

    public record ThemeChoice(string Key, string Label);
    public IReadOnlyList<ThemeChoice> ThemeChoices { get; } =
        [new(Settings.ThemeSystem, "System (same as Windows)"), new(Settings.ThemeLight, "Light"), new(Settings.ThemeDark, "Dark")];
    public string Theme { get => Settings.Theme; set { Settings.Theme = value; Raise(); } }

    public string DefaultQuality { get => Settings.DefaultQuality; set { Settings.DefaultQuality = value; Raise(); } }

    public int SaveToIndex
    {
        get => Settings.SaveTo.Mode == "folder" && HasSaveToFolder ? 1 : 0;
        set { Settings.SaveTo.Mode = value == 1 && HasSaveToFolder ? "folder" : "sameAsOriginal"; Raise(); }
    }
    public bool HasSaveToFolder => !string.IsNullOrEmpty(Settings.SaveTo.Folder);
    public string SaveToFolderLabel => Settings.SaveTo.Folder ?? "No folder chosen";

    public void SetFolder(string folder)
    {
        Settings.SaveTo.Folder = folder;
        Settings.SaveTo.Mode = "folder";
        Raise(nameof(SaveToFolderLabel)); Raise(nameof(HasSaveToFolder)); Raise(nameof(SaveToIndex));
    }

    // ---------- Audio and subtitles ----------

    public bool AudioMain { get => Settings.AudioTracks != TrackPlanner.AudioAll; set { if (value) SetAudio(TrackPlanner.AudioMain); } }
    public bool AudioAll { get => Settings.AudioTracks == TrackPlanner.AudioAll; set { if (value) SetAudio(TrackPlanner.AudioAll); } }
    void SetAudio(string v) { Settings.AudioTracks = v; Raise(nameof(AudioMain)); Raise(nameof(AudioAll)); }

    public bool SubsDrop { get => Settings.Subtitles != TrackPlanner.SubsKeepText; set { if (value) SetSubs(TrackPlanner.SubsDrop); } }
    public bool SubsKeep { get => Settings.Subtitles == TrackPlanner.SubsKeepText; set { if (value) SetSubs(TrackPlanner.SubsKeepText); } }
    void SetSubs(string v) { Settings.Subtitles = v; Raise(nameof(SubsDrop)); Raise(nameof(SubsKeep)); }

    // ---------- Graphics chip ----------

    public bool GraphicsChipAvailable => GraphicsChip.Available == true;

    public string GraphicsChipNote => GraphicsChip.Available switch
    {
        true => "About 3 to 6 times faster and easier on the processor. Copies are usually somewhat larger at the same " +
                "quality. Every copy still passes the same quality check; one that doesn't is redone on the processor.",
        false => "Not available on this computer: it needs an Intel graphics chip with Quick Sync.",
        _ => "Checking this computer's graphics chip…",
    };

    public string SizeLimitText
    {
        get => _limitText;
        set
        {
            _limitText = value;
            if (Units.TryParseLimitMb(value, out var mb))
            {
                Settings.DefaultSizeLimit.Mb = mb;
                foreach (var c in MenuChoices) c.SizeMb = mb;
            }
            Raise(); Raise(nameof(SizeLimitInvalid)); Raise(nameof(CanSave)); RaiseMenu();
        }
    }
    public bool SizeLimitInvalid => !Units.TryParseLimitMb(_limitText, out _);

    void SyncChoices() => Settings.ContextMenu.Choices = MenuChoices.Where(c => c.On).Select(c => c.Key).ToList();

    public bool MenuEnabled
    {
        get => Settings.ContextMenu.Enabled;
        set { Settings.ContextMenu.Enabled = value; Raise(); RaiseMenu(); }
    }

    /// <summary>The MSIX package declares a fixed menu, so the menu choices aren't offered there.</summary>
    public bool IsPackaged => AppPackage.IsPackaged;
    public bool MenuInvalid => !IsPackaged && !Settings.ContextMenu.IsValid;
    public bool CanSave => !MenuInvalid && !SizeLimitInvalid;

    public string MenuExplanation
    {
        get
        {
            var items = ShellMenu.Items(Settings.ContextMenu, Settings.DefaultSizeLimit.Mb, includeOpen: true);
            if (!Settings.ContextMenu.Enabled) return "The menu is turned off.";
            if (items.Count == 0) return "";
            if (MenuChoices.Count(c => c.On) == 1)
                return $"Only one choice is ticked, so the menu shows a single item, {items[0].Title}, that starts straight away. Tick two or more to get a submenu.";
            return "The menu shows \"Compress with ATS Encoder\" with a submenu of the ticked choices.";
        }
    }

    public string VersionText => $"Version {BuildInfo.Version}";

    public Settings Commit()
    {
        SyncChoices();
        return Settings;
    }

    void RaiseMenu() { Raise(nameof(MenuInvalid)); Raise(nameof(CanSave)); Raise(nameof(MenuExplanation)); }

    void Raise([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name is nameof(Settings) or "") RaiseMenu();
    }
}

public sealed class MenuChoice : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Key { get; }
    bool _on;
    int _mb;

    public MenuChoice(string key, bool on, int mb) { Key = key; _on = on; _mb = mb; }

    public bool On { get => _on; set { _on = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(On))); } }
    public int SizeMb { get => _mb; set { _mb = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label))); } }

    public string Label => Key == "under" ? $"Under {_mb} MB" : Qualities.FromKey(Key)!.Value.DisplayName();
    public string Note => Key == "under" ? "size limit at left"
        : $"about {Math.Round(Qualities.FromKey(Key)!.Value.TypicalSaving() * 100)}% smaller";
}
