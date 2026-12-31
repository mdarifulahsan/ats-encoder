using System.Globalization;
using System.Text.RegularExpressions;

namespace AtsEncoder.Core;

/// <summary>Builds ffmpeg argument lists. Always a list, never one string.</summary>
public static partial class FfmpegArgs
{
    public static string[] Probe(string input) =>
        ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", input];

    /// <summary>The preview's still picture: one frame at 10% of the duration, fitted inside
    /// <paramref name="box"/> pixels without enlarging, written as a JPEG. -ss before -i seeks fast to the nearest
    /// keyframe, which is close enough for a still. ffmpeg applies the rotation flag, so phone videos stand upright.</summary>
    public static string[] Thumbnail(string input, double durationSec, int box, string output) =>
    [
        "-hide_banner", "-loglevel", "error",
        "-ss", (Math.Max(0, durationSec) * 0.1).ToString("0.###", CultureInfo.InvariantCulture), "-i", input,
        "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn",
        "-vf", $"scale=w='min({box},iw)':h='min({box},ih)':force_original_aspect_ratio=decrease",
        "-q:v", "3", "-y", output,
    ];

    /// <summary>One exact frame at full size for the 100% comparison, as a PNG (lossless, so the
    /// copy's detail is shown as it is). -seek_timestamp makes -ss an absolute time stamp, so it means the same moment in
    /// the original and in a copy that kept its time stamps; ffmpeg decodes from the keyframe before it and gives the
    /// first frame at or after it. Rotation is applied, as players do. No scaling.</summary>
    public static string[] ExactFrame(string input, double timestamp, string output) =>
    [
        "-hide_banner", "-loglevel", "error", "-seek_timestamp", "1",
        "-ss", timestamp.ToString("0.######", CultureInfo.InvariantCulture), "-i", input,
        "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn", "-c:v", "png", "-pix_fmt", "rgb24", "-y", output,
    ];

    /// <summary>Audio bit rate per track: 128 kbps up to stereo, then 64 kbps per channel.</summary>
    public static int AudioKbps(int channels) => channels <= 2 ? 128 : 64 * channels;

    /// <summary>AAC for every kept audio track, at the rate for its channel count.</summary>
    static void AudioCodec(List<string> a, TrackPlan plan)
    {
        if (plan.Audio.Count == 0) return;
        a.AddRange(["-c:a", "aac", "-ar", "48000"]);
        for (int i = 0; i < plan.Audio.Count; i++) a.AddRange([$"-b:a:{i}", $"{AudioKbps(plan.Audio[i].Channels)}k"]);
    }

    static string Tag(string appVersion, Quality q, VideoEncoder encoder) =>
        $"comment=ATS Encoder {appVersion}; quality={q.Key()}" + (encoder == VideoEncoder.Processor ? "" : $"; encoder={encoder.Key()}");

    /// <summary>The whole file in one run. <paramref name="plan"/> says which audio tracks and text subtitles go in;
    /// null keeps the main audio track only.</summary>
    public static List<string> Encode(string input, ProbeInfo p, Quality q, string output, string appVersion, bool singleThread = false,
        VideoEncoder encoder = VideoEncoder.Processor, TrackPlan? plan = null)
    {
        plan ??= TrackPlanner.Plan(p, null);
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-n", "-i", input,
            "-map", $"0:{p.VideoStreamIndex}" };
        foreach (var t in plan.Audio) a.AddRange(["-map", $"0:{t.Index}"]);
        foreach (var t in plan.Subtitles) a.AddRange(["-map", $"0:{t.Index}"]);
        a.AddRange(encoder.VideoArgs(q, singleThread));
        AudioCodec(a, plan);
        if (plan.Subtitles.Count > 0) a.AddRange(["-c:s", "mov_text"]);
        a.AddRange(TrackPlanner.StreamTags(plan));
        a.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-metadata", Tag(appVersion, q, encoder), "-movflags", "+faststart", output]);
        return a;
    }

    // ---------- Resumable compression ----------

    /// <summary>The kept audio, in one pass with its original time stamps, so the joined copy stays in sync.</summary>
    public static List<string> EncodeAudio(string input, TrackPlan plan, string output)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-y", "-copyts", "-i", input };
        foreach (var t in plan.Audio) a.AddRange(["-map", $"0:{t.Index}"]);
        a.AddRange(["-vn", "-sn", "-dn"]);
        AudioCodec(a, plan);
        a.Add(output);
        return a;
    }

    /// <summary>
    /// The video from <paramref name="resumeAt"/> to the end, written as chunks of about <paramref name="segmentSec"/>
    /// seconds (MPEG-TS, numbered from <paramref name="firstIndex"/>). The list file gets a line as each chunk is
    /// finished. Time stamps stay the original ones (-copyts), shifted by <paramref name="tsOffset"/> so the encoder's
    /// first frames, which come slightly before 0, aren't dropped; the join shifts them back. Each chunk starts with a
    /// key frame, so the chunks join without re-encoding. -ss before -i cuts at the exact frame.
    /// </summary>
    public static List<string> EncodeSegments(string input, ProbeInfo p, Quality q, VideoEncoder encoder, string workDir,
        int firstIndex, double resumeAt, string listPath, double segmentSec, double tsOffset)
    {
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y", "-copyts" };
        if (resumeAt > 0) a.AddRange(["-ss", resumeAt.ToString("0.######", CultureInfo.InvariantCulture)]);
        a.AddRange(["-i", input, "-map", $"0:{p.VideoStreamIndex}", "-an", "-sn", "-dn"]);
        a.AddRange(encoder.VideoArgs(q));
        var seg = segmentSec.ToString("0.###", CultureInfo.InvariantCulture);
        a.AddRange(["-output_ts_offset", tsOffset.ToString("0.###", CultureInfo.InvariantCulture),
            "-force_key_frames", $"expr:gte(t,n_forced*{seg})",
            "-f", "segment", "-segment_time", seg, "-segment_format", "mpegts", "-segment_format_options", "mpegts_copyts=1",
            "-muxdelay", "0", "-muxpreload", "0",
            "-segment_list", listPath, "-segment_list_type", "csv", "-segment_list_flags", "+live",
            "-segment_start_number", firstIndex.ToString(CultureInfo.InvariantCulture),
            Path.Combine(workDir, "seg%05d.ts")]);
        return a;
    }

    /// <summary>The joined video, the audio pass and the original's metadata and chapters, copied into the MP4, with
    /// the kept text subtitles converted from the original. Time stamps go back to the original ones (-itsoffset), and
    /// the MP4 keeps them as they are.</summary>
    public static List<string> JoinSegments(string videoTs, string? audio, string input, Quality q, VideoEncoder encoder,
        string output, string appVersion, double tsOffset, TrackPlan? plan = null)
    {
        plan ??= TrackPlan.None;
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-n", "-copyts",
            "-itsoffset", (-tsOffset).ToString("0.###", CultureInfo.InvariantCulture), "-i", videoTs };
        if (audio is not null) a.AddRange(["-i", audio]);
        int src = audio is null ? 1 : 2;
        a.AddRange(["-i", input, "-map", "0:v:0"]);
        if (audio is not null) a.AddRange(["-map", "1:a"]);
        foreach (var t in plan.Subtitles) a.AddRange(["-map", $"{src}:{t.Index}"]);
        a.AddRange(["-c", "copy"]);
        if (plan.Subtitles.Count > 0) a.AddRange(["-c:s", "mov_text"]);
        if (audio is not null) a.AddRange(TrackPlanner.StreamTags(plan));
        else a.AddRange(TrackPlanner.StreamTags(plan with { Audio = [], DefaultAudio = null }));
        a.AddRange(["-avoid_negative_ts", "disabled",
            "-map_metadata", src.ToString(CultureInfo.InvariantCulture), "-map_chapters", src.ToString(CultureInfo.InvariantCulture),
            "-metadata", Tag(appVersion, q, encoder), "-movflags", "+faststart", output]);
        return a;
    }

    /// <summary>Counts the video frames by reading the packets (no decoding).</summary>
    public static string[] CountFrames(string input) =>
        ["-v", "error", "-select_streams", "v:0", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", input];

    /// <summary>Every frame time in one chunk, to find where the next chunk starts.</summary>
    public static string[] FrameTimes(string input) =>
        ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", input];

    /// <summary>A one-second test encode on the graphics chip: exit code 0 means Quick Sync works on this computer
    /// (an Intel graphics chip with a working driver). Writes nothing.</summary>
    public static string[] QuickSyncTest() =>
    [
        "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=1",
        .. VideoEncoder.QuickSync.VideoArgs(Quality.Maximum), "-f", "null", "-",
    ];

    /// <summary>SSIM of the copy against the original. No -loglevel error: the summary is printed at info level.
    /// ts_sync_mode=nearest pairs frames by the nearest time stamp. Without it, MKV sources (time stamps rounded to the
    /// millisecond) get each copy frame paired with the previous source frame, and a good copy scores about 0.96.</summary>
    public static List<string> Ssim(string output, string input, int sourceVideoIndex) =>
    [
        "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", output, "-i", input, "-lavfi",
        $"[0:v:0]settb=AVTB,setpts=PTS-STARTPTS[x];[1:{sourceVideoIndex}]settb=AVTB,setpts=PTS-STARTPTS[y];[x][y]ssim=ts_sync_mode=nearest",
        "-f", "null", "-",
    ];

    /// <summary>One sample for the size estimate in a single run: the source is read and decoded once, and three
    /// outputs are written: the untouched video (stream copy) and the same frames encoded at Maximum and Smallest file
    /// (CRF 17 and 20 on the processor), with the encoder the real compression will use.
    /// -noaccurate_seek starts the decoder at the same keyframe the copy starts at, and every output stops after the
    /// same frame count (a time limit lets the copy run a few frames longer), so all three hold the same frames.
    /// Writes only to the app's own temp folder. Progress goes to stdout: an encode is the first output, so its
    /// "frame=" count follows the slow part (the copy would race ahead).</summary>
    public static List<string> Sample(string input, int videoIndex, double start, int frames,
        string copy, string out17, string out20, bool singleThread, VideoEncoder encoder = VideoEncoder.Processor)
    {
        var n = frames.ToString(CultureInfo.InvariantCulture);
        var a = new List<string> { "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-stats_period", "0.25",
            "-y", "-noaccurate_seek", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture), "-i", input };
        foreach (var (q, output) in new[] { (Quality.Maximum, out17), (Quality.Smallest, out20) })
        {
            a.AddRange(["-map", $"0:{videoIndex}", "-frames:v", n]);
            a.AddRange(encoder.VideoArgs(q, singleThread));
            a.Add(output);
        }
        a.AddRange(["-map", $"0:{videoIndex}", "-frames:v", n, "-c", "copy", copy]);
        return a;
    }

    /// <summary>Parses "frame=42" from -progress output.</summary>
    public static int? ParseProgressFrame(string line) =>
        line.StartsWith("frame=", StringComparison.Ordinal) &&
        int.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) && f >= 0 ? f : null;

    /// <summary>Reads the last "All:" value from the ssim filter's summary.</summary>
    public static double? ParseSsim(IEnumerable<string> stderr)
    {
        double? last = null;
        foreach (var line in stderr)
        {
            var m = SsimRegex().Match(line);
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) last = v;
        }
        return last;
    }

    /// <summary>Parses "out_time_us=123" from -progress output. Returns null for N/A or other keys.</summary>
    public static double? ParseProgressSeconds(string line)
    {
        if (!line.StartsWith("out_time_us=", StringComparison.Ordinal)) return null;
        return long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0 ? us / 1e6 : null;
    }

    [GeneratedRegex(@"All:([\d.]+)")]
    private static partial Regex SsimRegex();
}
