using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AtsEncoder.Core;

/// <summary>Everything lives in %LOCALAPPDATA%\ATS Encoder\.</summary>
public static class AppPaths
{
    public static string Root { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ATS Encoder");
    public static string Settings => Path.Combine(Root, "settings.json");
    public static string Queue => Path.Combine(Root, "queue.json");
    public static string Menu => Path.Combine(Root, "menu.json");
    public static string Logs => Path.Combine(Root, "logs");
    public static string History => Path.Combine(Root, "history.db");
    public static string Temp => Path.Combine(Path.GetTempPath(), "ATS Encoder");
}

public static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Writes *.tmp first, then replaces the file, so a reader never sees half a file.</summary>
    public static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }

    public static void Write<T>(string path, T value) => WriteAtomic(path, JsonSerializer.Serialize(value, Options));
}

public sealed class SaveToSettings
{
    /// <summary>"sameAsOriginal" or "folder".</summary>
    public string Mode { get; set; } = "sameAsOriginal";
    public string? Folder { get; set; }
}

public sealed class SizeLimitDefault
{
    public bool Enabled { get; set; }
    public int Mb { get; set; } = 200;
}

public sealed class ContextMenuSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Any of "max", "high", "balanced", "smallest", "under".</summary>
    public List<string> Choices { get; set; } = ["max", "high", "balanced", "smallest"];
    public bool ShowOpen { get; set; } = true;

    public static readonly string[] Order = ["max", "high", "balanced", "smallest", "under"];
    public IEnumerable<string> OrderedChoices => Order.Where(Choices.Contains);
    public bool IsValid => !Enabled || Choices.Any(Order.Contains);
}

public sealed class Settings
{
    public int Schema { get; set; } = 1;
    public string DefaultQuality { get; set; } = "max";
    public SaveToSettings SaveTo { get; set; } = new();
    public bool IncludeSubfolders { get; set; } = true;
    public SizeLimitDefault DefaultSizeLimit { get; set; } = new();
    public bool KeepAwake { get; set; } = true;
    public bool LowPriority { get; set; } = true;
    public bool NotifyWhenDone { get; set; } = true;
    /// <summary>Compress on the graphics chip (Intel Quick Sync) when this computer has one: faster, files somewhat larger.</summary>
    public bool UseGraphicsChip { get; set; }
    public bool CheckForUpdates { get; set; } = true;
    public bool SendUsageData { get; set; } // stays false and unused until a privacy decision is made
    /// <summary>"main" or "all".</summary>
    public string AudioTracks { get; set; } = TrackPlanner.AudioMain;
    /// <summary>"drop" or "keepText".</summary>
    public string Subtitles { get; set; } = TrackPlanner.SubsDrop;
    /// <summary>Record each queue in history.db for the History window.</summary>
    public bool KeepHistory { get; set; } = true;
    public ContextMenuSettings ContextMenu { get; set; } = new();
    /// <summary>"system" (the same as Windows), "light" or "dark".</summary>
    public string Theme { get; set; } = ThemeSystem;
    public string? LastRunVersion { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }

    public const string ThemeSystem = "system", ThemeLight = "light", ThemeDark = "dark";

    public Quality DefaultQualityValue => Qualities.FromKey(DefaultQuality) ?? Quality.Maximum;

    public Settings Clone() => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(this, JsonFile.Options), JsonFile.Options)!;
}

public static class SettingsStore
{
    /// <summary>Loads settings. A damaged file falls back to the defaults and is renamed to settings.bad.json.</summary>
    public static Settings Load(string? path = null)
    {
        path ??= AppPaths.Settings;
        if (!File.Exists(path)) return new Settings();
        try
        {
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), JsonFile.Options) ?? new Settings();
            return Migrate(s);
        }
        catch (Exception e) when (e is JsonException or IOException or NotSupportedException)
        {
            Log.Write($"settings.json is damaged ({e.Message}); using defaults.");
            try { File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, "settings.bad.json"), overwrite: true); } catch (IOException) { }
            return new Settings();
        }
    }

    /// <summary>Schema migrations live here, never in the UI.</summary>
    static Settings Migrate(Settings s)
    {
        s.SaveTo ??= new();
        s.DefaultSizeLimit ??= new();
        s.ContextMenu ??= new();
        s.ContextMenu.Choices ??= [];
        if (!Units.TryParseLimitMb(s.DefaultSizeLimit.Mb.ToString(), out _)) s.DefaultSizeLimit.Mb = 200;
        if (s.AudioTracks is not (TrackPlanner.AudioMain or TrackPlanner.AudioAll)) s.AudioTracks = TrackPlanner.AudioMain;
        if (s.Subtitles is not (TrackPlanner.SubsDrop or TrackPlanner.SubsKeepText)) s.Subtitles = TrackPlanner.SubsDrop;
        if (s.Theme is not (Settings.ThemeLight or Settings.ThemeDark)) s.Theme = Settings.ThemeSystem;
        s.Schema = 1;
        return s;
    }

    public static void Save(Settings s, string? path = null) => JsonFile.Write(path ?? AppPaths.Settings, s);
}

/// <summary>The small file the right-click menu reads.</summary>
public sealed record MenuFile(int Schema, bool Enabled, IReadOnlyList<string> Choices, int SizeLimitMb, bool ShowOpen)
{
    public static MenuFile From(Settings s) =>
        new(1, s.ContextMenu.Enabled, s.ContextMenu.OrderedChoices.ToList(), s.DefaultSizeLimit.Mb, s.ContextMenu.ShowOpen);

    public void Save(string? path = null) => JsonFile.Write(path ?? AppPaths.Menu, this);
}
