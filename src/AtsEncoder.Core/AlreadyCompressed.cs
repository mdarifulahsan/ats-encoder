using System.Globalization;

namespace AtsEncoder.Core;

/// <summary>
/// Videos already compressed by another tool. The per-file sample estimate
/// says how much the row's choice would save. Below <see cref="MinSaving"/> the row is skipped and locked; there is no
/// override. Without an estimate nothing is skipped: the app never blocks on a guess.
/// </summary>
public static class AlreadyCompressed
{
    /// <summary>Less than this share saved is not worth a new copy.</summary>
    public const double MinSaving = 0.15;

    /// <summary>The share the row's choice would save (negative when the copy would be larger), or null without an estimate.</summary>
    public static double? EstimatedSaving(Job j) =>
        SizeMath.ForRow(j) is long b && j.SourceBytes > 0 ? 1 - b / (double)j.SourceBytes : null;

    /// <summary>The test says this video is already compressed.</summary>
    public static bool Looks(Job j) =>
        !j.IsOwnOutput && EstimatedSaving(j) is double s && s < MinSaving;

    /// <summary>The reason shown on the row.</summary>
    public static string Message(Job j)
    {
        var s = EstimatedSaving(j) ?? 0;
        return s <= 0.005
            ? "A new copy would likely be larger than the original."
            : $"A new copy would save only about {Percent(s)}.";
    }

    /// <summary>Unticks a row the test says is already compressed. The row is then locked: no tick, quality or size changes.</summary>
    public static void Apply(Job j)
    {
        if (j.IsEditable && j.Ticked && Looks(j)) j.Ticked = false;
    }

    static string Percent(double share) => Math.Round(Math.Clamp(share, 0, 1) * 100).ToString(CultureInfo.CurrentCulture) + "%";
}
