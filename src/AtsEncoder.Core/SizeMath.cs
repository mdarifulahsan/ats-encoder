namespace AtsEncoder.Core;

/// <summary>Size estimate arithmetic and the choice of starting quality.</summary>
public static class SizeMath
{
    public const double SafetyMargin = 0.95;

    /// <summary>Ratios for all four qualities from the measured Maximum and Smallest file ratios. Size falls about
    /// geometrically with the quality value, so the middle qualities sit on that curve at their value's position
    /// (thirds for x264's CRF 17–20).</summary>
    public static Dictionary<Quality, double> Interpolate(double rMax, double rSmallest, VideoEncoder encoder = VideoEncoder.Processor) =>
        Qualities.All.ToDictionary(q => q, q => q switch
        {
            Quality.Maximum => rMax,
            Quality.Smallest => rSmallest,
            _ => rMax * Math.Pow(rSmallest / rMax, encoder.Position(q)),
        });

    /// <summary>Estimated size = ratio × video bytes + kept audio + 1% for the container. Counts the main audio track
    /// unless <paramref name="plan"/> says otherwise; <see cref="Job.Estimate"/> moves it to the job's own tracks.</summary>
    public static SizeEstimate Build(ProbeInfo p, double rMax, double rSmallest, DateTime nowUtc, VideoEncoder encoder = VideoEncoder.Processor,
        TrackPlan? plan = null)
    {
        long audio = AudioBytes(p, plan ?? TrackPlanner.Plan(p, null));
        long video = p.VideoBytes;
        var bytes = Interpolate(rMax, rSmallest, encoder).ToDictionary(kv => kv.Key, kv => (long)((kv.Value * video + audio) * 1.01));
        return new SizeEstimate(bytes, nowUtc, encoder, audio);
    }

    /// <summary>Bytes of AAC audio for the kept tracks, at the rates the encoder uses. Subtitles are too small to count.</summary>
    public static long AudioBytes(ProbeInfo p, TrackPlan plan) =>
        plan.Audio.Sum(a => (long)(FfmpegArgs.AudioKbps(a.Channels) * 1000 / 8.0 * p.DurationSec));

    /// <summary>The highest quality whose estimate fits under the limit with a 5% margin, else Smallest file.
    /// Without an estimate, start at Maximum.</summary>
    public static Quality PickStart(SizeEstimate? e, long limit)
    {
        if (e is null) return Quality.Maximum;
        foreach (var q in Qualities.All)
            if (e.Bytes.TryGetValue(q, out var b) && b <= limit * SafetyMargin) return q;
        return Quality.Smallest;
    }

    /// <summary>The size shown in the Estimated size column for the row's choice, or null while there is none.</summary>
    public static long? ForRow(Job j)
    {
        var q = j.IsSizeMode ? PickStart(j.Estimate, j.SizeLimitBytes!.Value) : j.Quality;
        if (j.Estimate?.Bytes.TryGetValue(q, out var b) == true) return b;
        return null;
    }

    /// <summary>What to show while the measured estimate isn't there yet: the estimate from the samples finished so
    /// far, else a rough guess from the typical percentages (Qualities.TypicalSaving). Display only.</summary>
    public static SizeEstimate Provisional(Job j) => j.ProvisionalEstimate ?? new SizeEstimate(
        Qualities.All.ToDictionary(q => q, q => (long)(j.SourceBytes * (1 - q.TypicalSaving()))), DateTime.MinValue);

    /// <summary>The provisional size for the row's choice.</summary>
    public static long ProvisionalForRow(Job j)
    {
        var e = Provisional(j);
        var q = j.IsSizeMode ? PickStart(e, j.SizeLimitBytes!.Value) : j.Quality;
        return e.Bytes[q];
    }

    /// <summary>Like ForRow, but falls back to the provisional numbers (for totals).</summary>
    public static long ForTotal(Job j)
    {
        if (ForRow(j) is long b) return b;
        if (j.ProvisionalEstimate is not null) return ProvisionalForRow(j);
        var q = j.IsSizeMode ? Quality.Maximum : j.Quality;
        return (long)(j.SourceBytes * (1 - q.TypicalSaving()));
    }
}
