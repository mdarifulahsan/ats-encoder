using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AtsEncoder.Core;

public sealed record ProbeResult(ProbeInfo? Info, string? Refusal)
{
    public bool Supported => Info is not null && Refusal is null;
}

/// <summary>Reads <c>ffprobe -print_format json -show_format -show_streams</c> output.</summary>
public static partial class ProbeParser
{
    public const string MsgUnreadable = "Can't read this video. It may be damaged.";
    public const string MsgHdr = "HDR video isn't supported yet.";
    public const string MsgTenBit = "10-bit video isn't supported yet.";
    public const string MsgFormat = "This video format isn't supported.";

    static readonly HashSet<string> TextSubCodecs = ["subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text"];

    public static ProbeResult Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return new(null, MsgUnreadable); }
        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
                return new(null, MsgUnreadable);
            root.TryGetProperty("format", out var format);

            JsonElement? video = null;
            var audio = new List<AudioTrack>();
            var subs = new List<SubtitleTrack>();
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                int index = Int(s, "index") ?? -1;
                if (type == "video" && video is null && Disp(s, "attached_pic") != 1) video = s;
                else if (type == "audio")
                    audio.Add(new AudioTrack(index, Str(s, "codec_name") ?? "unknown", Int(s, "channels") ?? 2,
                        Tag(s, "language"), Tag(s, "title") ?? Tag(s, "name"), Disp(s, "default") == 1, Long(s, "bit_rate") ?? TagBps(s)));
                else if (type == "subtitle")
                {
                    var codec = Str(s, "codec_name") ?? "unknown";
                    subs.Add(new SubtitleTrack(index, codec, TextSubCodecs.Contains(codec), Tag(s, "language"),
                        Tag(s, "title") ?? Tag(s, "name"), Disp(s, "default") == 1, Disp(s, "forced") == 1));
                }
            }
            if (video is not JsonElement v) return new(null, MsgUnreadable);

            double duration = Dbl(format, "duration") ?? Dbl(v, "duration") ?? 0;
            if (duration <= 0) return new(null, MsgUnreadable);

            int width = Int(v, "width") ?? 0, height = Int(v, "height") ?? 0;
            if (width <= 0 || height <= 0) return new(null, MsgUnreadable);
            int rotation = Rotation(v);
            if (Math.Abs(rotation) % 180 == 90) (width, height) = (height, width);

            var pixFmt = Str(v, "pix_fmt") ?? "";
            int bitDepth = Int(v, "bits_per_raw_sample") ?? BitDepthFromPixFmt(pixFmt);
            var codecName = Str(v, "codec_name");
            var tagComment = format.ValueKind == JsonValueKind.Object ? Tag(format, "comment") : null;

            var info = new ProbeInfo(
                Int(v, "index") ?? 0, codecName ?? "unknown", width, height,
                Fraction(Str(v, "avg_frame_rate")) is double f && f > 0 ? f : Fraction(Str(v, "r_frame_rate")) ?? 0,
                duration, pixFmt, bitDepth, Str(v, "color_transfer"), Str(v, "color_primaries"), rotation,
                audio, subs,
                tagComment is not null && OutputNamer.IsOwnTag(tagComment) ? tagComment : null,
                Long(format, "size") ?? 0, Long(v, "bit_rate") ?? TagBps(v), Dbl(v, "start_time") ?? 0);

            if (codecName is null or "unknown" || string.IsNullOrEmpty(pixFmt)) return new(info, MsgFormat);
            if (info.ColorTransfer is "smpte2084" or "arib-std-b67" || info.ColorPrimaries == "bt2020") return new(info, MsgHdr);
            if (bitDepth > 8) return new(info, MsgTenBit);
            return new(info, null);
        }
    }

    public static int BitDepthFromPixFmt(string pixFmt)
    {
        var m = BitDepthRegex().Match(pixFmt);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 8;
    }

    static int Rotation(JsonElement v)
    {
        if (v.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var sd in list.EnumerateArray())
                if (Dbl(sd, "rotation") is double r) return (int)Math.Round(r);
        return Tag(v, "rotate") is string t && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rr) ? rr : 0;
    }

    public static double? Fraction(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var parts = s.Split('/');
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        if (parts.Length == 1) return n;
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || d == 0) return null;
        return n / d;
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p)
            ? p.ValueKind switch { JsonValueKind.String => p.GetString(), JsonValueKind.Number => p.GetRawText(), _ => null }
            : null;

    static double? Dbl(JsonElement e, string name) =>
        Str(e, name) is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    static int? Int(JsonElement e, string name) => Dbl(e, name) is double d ? (int)d : null;
    static long? Long(JsonElement e, string name) => Dbl(e, name) is double d ? (long)d : null;

    static int? Disp(JsonElement s, string name) =>
        s.TryGetProperty("disposition", out var d) ? Int(d, name) : null;

    static string? Tag(JsonElement s, string name)
    {
        if (!s.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in tags.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value.GetString();
        return null;
    }

    /// <summary>MKV files store the stream bit rate as a BPS tag.</summary>
    static long? TagBps(JsonElement s)
    {
        if (!s.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in tags.EnumerateObject())
            if (p.Name.StartsWith("BPS", StringComparison.OrdinalIgnoreCase) && long.TryParse(p.Value.GetString(), out var b)) return b;
        return null;
    }

    [GeneratedRegex(@"p(\d{1,2})(le|be)$")]
    private static partial Regex BitDepthRegex();
}
