using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace AtsEncoder.Core;

public sealed record FfmpegInfo(string Version, string Build, string License, string Source, string FfmpegSha256);

public sealed record ReleaseNote(string Version, string Date, List<string> Items);

/// <summary>build-info.json, release-notes.json and ffmpeg.json, embedded at build time.</summary>
public static class BuildInfo
{
    public const string ProductName = "ATS Encoder";
    /// <summary>Shown in the About window.</summary>
    public const string Publisher = "ATS Encoder";
    /// <summary>update.json in the repository: the latest version and where to get it. Null turns the check off.</summary>
    public static readonly string? UpdateUrl = "https://raw.githubusercontent.com/sislamats-blip/ats-encoder/main/update.json";

    static readonly JsonElement Build = Load("build-info.json");
    public static string Version => Str(Build, "version") ?? "0.0.0";
    public static string Commit => Str(Build, "commit") ?? "unknown";
    public static string Built => Str(Build, "built") ?? "";
    /// <summary>Empty on developer builds, which show "Development build" instead.</summary>
    public static string? Released => Str(Build, "released") is { Length: > 0 } r ? r : null;

    public static FfmpegInfo Ffmpeg { get; } = JsonSerializer.Deserialize<FfmpegInfo>(Raw("ffmpeg.json") ?? "{}", JsonFile.Options)
        ?? new FfmpegInfo("unknown", "", "", "", "");

    public static IReadOnlyList<ReleaseNote> ReleaseNotes { get; } =
        JsonSerializer.Deserialize<List<ReleaseNote>>(Raw("release-notes.json") ?? "[]", JsonFile.Options) ?? [];

    public static ReleaseNote? CurrentNotes => ReleaseNotes.FirstOrDefault(n => n.Version == Version);

    public static string VersionLine => $"Version {Version} · " + (Released is string r ? $"Released {FormatDate(r)}" : "Development build");

    public static string FormatDate(string isoDate) =>
        DateTime.TryParse(isoDate, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
            ? d.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : isoDate;

    /// <summary>Compares three-part versions such as 1.0.0 and 1.2.0.</summary>
    public static int CompareVersions(string a, string b) =>
        System.Version.TryParse(a, out var va) && System.Version.TryParse(b, out var vb) ? va.CompareTo(vb) : string.CompareOrdinal(a, b);

    /// <summary>The What's new banner shows once after an update, never after a fresh install.</summary>
    public static bool ShouldShowWhatsNew(string? lastRunVersion, string current) =>
        lastRunVersion is not null && CompareVersions(lastRunVersion, current) < 0;

    static string? Raw(string name)
    {
        using var s = typeof(BuildInfo).Assembly.GetManifestResourceStream(name);
        if (s is null) return null;
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    static JsonElement Load(string name) =>
        Raw(name) is string json ? JsonDocument.Parse(json).RootElement.Clone() : default;

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}

/// <summary>Details for support. Never includes file names, paths or the user name.</summary>
public static class SystemInfo
{
    public static string WindowsVersion()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var name = k?.GetValue("ProductName") as string ?? "Windows";
            var build = Environment.OSVersion.Version.Build;
            if (build >= 22000) name = name.Replace("Windows 10", "Windows 11"); // ProductName still says 10 on 11
            var display = k?.GetValue("DisplayVersion") as string;
            var ubr = k?.GetValue("UBR");
            return $"{name} {display} (build {build}{(ubr is int u ? "." + u : "")})".Replace("  ", " ");
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return Environment.OSVersion.VersionString;
        }
    }

    public static string Processor()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return ((k?.GetValue("ProcessorNameString") as string)?.Trim() ?? "Unknown") + $", {Environment.ProcessorCount} threads";
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return "Unknown"; }
    }

    public static string Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? $"{Math.Round(m.ullTotalPhys / 1073741824.0)} GB" : "Unknown";
    }

    public static string SupportDetails(string installedFrom) => string.Join(Environment.NewLine,
        $"{BuildInfo.ProductName} {BuildInfo.Version} (build {BuildInfo.Commit}, {BuildInfo.Built})",
        $"Released: {BuildInfo.Released ?? "development build"}",
        $"Installed from: {installedFrom}",
        $"FFmpeg: {BuildInfo.Ffmpeg.Version} ({BuildInfo.Ffmpeg.Build})",
        $"Windows: {WindowsVersion()}",
        $"Processor: {Processor()}",
        $"Memory: {Memory()}");

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
}

/// <summary>Keeps the computer awake while a job runs. Call from a long-lived thread (the UI thread).</summary>
public static class Power
{
    const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;

    public static void KeepAwake(bool on) => SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
}
