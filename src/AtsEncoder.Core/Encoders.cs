using System.Globalization;

namespace AtsEncoder.Core;

/// <summary>What compresses the video: x264 on the processor, or Intel Quick Sync on the graphics chip
/// (a separate preset with its own measured quality).</summary>
public enum VideoEncoder { Processor, QuickSync }

public static class Encoders
{
    /// <summary>
    /// The encoder's quality value for each of the four qualities: the x264 CRF, or the Quick Sync ICQ level
    /// (-global_quality). The Quick Sync values were measured on phone, talk, animation and stock footage (December 2026):
    /// at 24 an animated clip scored SSIM 0.980, right at the check's limit, so Smallest file stops at 23.
    /// </summary>
    public static int QualityValue(this VideoEncoder e, Quality q) => e switch
    {
        VideoEncoder.QuickSync => q switch { Quality.Maximum => 18, Quality.High => 20, Quality.Balanced => 21, _ => 23 },
        _ => q.Crf(),
    };

    /// <summary>Where a quality sits between Maximum (0) and Smallest file (1), for interpolating the estimate.</summary>
    public static double Position(this VideoEncoder e, Quality q)
    {
        double lo = e.QualityValue(Quality.Maximum), hi = e.QualityValue(Quality.Smallest);
        return (e.QualityValue(q) - lo) / (hi - lo);
    }

    /// <summary>Short key for the log and the tag inside the output file.</summary>
    public static string Key(this VideoEncoder e) => e == VideoEncoder.QuickSync ? "qsv" : "x264";

    /// <summary>Name in the app.</summary>
    public static string DisplayName(this VideoEncoder e) => e == VideoEncoder.QuickSync ? "graphics chip" : "processor";

    /// <summary>The ffmpeg video options for one quality, after the stream mapping. Both encoders write 8-bit
    /// 4:2:0 H.264 (Quick Sync takes it as NV12) and keep every frame's time stamp.</summary>
    public static string[] VideoArgs(this VideoEncoder e, Quality q, bool singleThread = false)
    {
        var v = e.QualityValue(q).ToString(CultureInfo.InvariantCulture);
        return e switch
        {
            VideoEncoder.QuickSync => ["-c:v", "h264_qsv", "-preset", "medium", "-global_quality", v,
                "-pix_fmt", "nv12", "-fps_mode", "passthrough"],
            _ => singleThread
                ? ["-c:v", "libx264", "-preset", "medium", "-crf", v, "-pix_fmt", "yuv420p", "-fps_mode", "passthrough", "-threads", "1"]
                : ["-c:v", "libx264", "-preset", "medium", "-crf", v, "-pix_fmt", "yuv420p", "-fps_mode", "passthrough"],
        };
    }
}
