using System.Globalization;

namespace AtsEncoder.Core;

public static class Qualities
{
    public static readonly Quality[] All = [Quality.Maximum, Quality.High, Quality.Balanced, Quality.Smallest];

    public static int Crf(this Quality q) => (int)q;

    /// <summary>Name in the app: Maximum, High, Balanced, Smallest file.</summary>
    public static string DisplayName(this Quality q) => q switch
    {
        Quality.Maximum => "Maximum",
        Quality.High => "High",
        Quality.Balanced => "Balanced",
        _ => "Smallest file",
    };

    /// <summary>Name in the right-click menu, which has no Quality label.</summary>
    public static string MenuName(this Quality q) => q switch
    {
        Quality.Smallest => "Smallest file",
        _ => q.DisplayName() + " quality",
    };

    /// <summary>Short key used in file names, settings and the command line.</summary>
    public static string Key(this Quality q) => q switch
    {
        Quality.Maximum => "max",
        Quality.High => "high",
        Quality.Balanced => "balanced",
        _ => "smallest",
    };

    public static Quality? FromKey(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "max" or "maximum" => Quality.Maximum,
        "high" => Quality.High,
        "balanced" => Quality.Balanced,
        "smallest" => Quality.Smallest,
        _ => null,
    };

    /// <summary>A typical share saved, used only when a file has no estimate.</summary>
    public static double TypicalSaving(this Quality q) => q switch
    {
        Quality.Maximum => 0.70,
        Quality.High => 0.75,
        Quality.Balanced => 0.79,
        _ => 0.82,
    };

    public static Quality? Next(this Quality q) => q == Quality.Smallest ? null : (Quality)((int)q + 1);
}

public static class Units
{
    /// <summary>MB as File Explorer counts it.</summary>
    public const long MB = 1_048_576;
    public const int MinLimitMb = 1, MaxLimitMb = 100_000;

    public static string Size(long bytes)
    {
        if (bytes <= 0) return "0 KB";
        double mb = bytes / (double)MB;
        if (mb >= 1024) return (mb / 1024).ToString(mb >= 10240 ? "0" : "0.0", CultureInfo.CurrentCulture) + " GB";
        if (mb >= 10) return mb.ToString("#,0", CultureInfo.CurrentCulture) + " MB";
        if (mb >= 1) return mb.ToString("0.0", CultureInfo.CurrentCulture) + " MB";
        return Math.Max(1, bytes / 1024).ToString("#,0", CultureInfo.CurrentCulture) + " KB";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s"
        : $"{Math.Max(0, t.Seconds)} s";

    /// <summary>Video length as 1:42 or 1:02:03.</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    /// <summary>Parses a size-limit entry: a whole number of MB from 1 to 100,000.</summary>
    public static bool TryParseLimitMb(string? text, out int mb)
    {
        mb = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return int.TryParse(text.Trim().Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out mb)
            && mb is >= MinLimitMb and <= MaxLimitMb;
    }
}
