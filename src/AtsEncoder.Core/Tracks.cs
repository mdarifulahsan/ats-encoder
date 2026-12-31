using System.Globalization;

namespace AtsEncoder.Core;

/// <summary>The streams that go into one copy, resolved from a <see cref="TrackChoice"/> against the probe: the kept
/// audio tracks in source order, the one that plays first, and the kept text subtitles.</summary>
public sealed record TrackPlan(IReadOnlyList<AudioTrack> Audio, AudioTrack? DefaultAudio, IReadOnlyList<SubtitleTrack> Subtitles)
{
    public static readonly TrackPlan None = new([], null, []);
}

/// <summary>Audio tracks and subtitles.</summary>
public static class TrackPlanner
{
    public const string AudioMain = "main", AudioAll = "all";
    public const string SubsDrop = "drop", SubsKeepText = "keepText";

    public const string MsgPictureSubs = "Picture subtitles can't be kept in MP4";
    public const string MsgNoSound = "The copy will have no sound.";

    /// <summary>Version 1's choice, and the default: the main audio track, no subtitles.</summary>
    public static TrackChoice Default(ProbeInfo p) => FromSettings(p, AudioMain, SubsDrop);

    /// <summary>The choice Settings makes for this file (the starting ticks of the Tracks dialog, too).</summary>
    public static TrackChoice FromSettings(ProbeInfo p, string? audioMode, string? subsMode)
    {
        var main = p.MainAudio;
        IReadOnlyList<int> audio = audioMode == AudioAll ? p.Audio.Select(a => a.Index).ToList()
            : main is null ? [] : [main.Index];
        IReadOnlyList<int> subs = subsMode == SubsKeepText ? p.Subtitles.Where(s => s.IsText).Select(s => s.Index).ToList() : [];
        return new TrackChoice(audio, main?.Index, subs);
    }

    /// <summary>The streams a choice keeps. Indexes the file doesn't have are ignored, and picture subtitles are never
    /// kept (MP4 can't hold them). Exactly one kept audio track plays first: the chosen one, else the first kept.</summary>
    public static TrackPlan Plan(ProbeInfo p, TrackChoice? choice)
    {
        choice ??= Default(p);
        var audio = p.Audio.Where(a => choice.AudioIndexes.Contains(a.Index)).ToList();
        var first = audio.FirstOrDefault(a => a.Index == choice.DefaultAudioIndex) ?? audio.FirstOrDefault();
        var subs = p.Subtitles.Where(s => s.IsText && choice.SubtitleIndexes.Contains(s.Index)).ToList();
        return new TrackPlan(audio, first, subs);
    }

    /// <summary>True when two choices keep the same tracks with the same one playing first.</summary>
    public static bool Same(TrackChoice? a, TrackChoice? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.DefaultAudioIndex == b.DefaultAudioIndex
            && a.AudioIndexes.Order().SequenceEqual(b.AudioIndexes.Order())
            && a.SubtitleIndexes.Order().SequenceEqual(b.SubtitleIndexes.Order()));

    /// <summary>Files with more than one audio track or any subtitles get a Tracks button.</summary>
    public static bool HasChoice(ProbeInfo? p) => p is not null && (p.Audio.Count > 1 || p.Subtitles.Count > 0);

    /// <summary>"3 audio · 2 subtitles", for the row.</summary>
    public static string CountText(ProbeInfo p)
    {
        var parts = new List<string> { $"{p.Audio.Count} audio" };
        if (p.Subtitles.Count > 0) parts.Add(p.Subtitles.Count == 1 ? "1 subtitle" : $"{p.Subtitles.Count} subtitles");
        return string.Join(" · ", parts);
    }

    /// <summary>What the copy keeps, for the details line: "2 audio tracks, 1 subtitle kept".</summary>
    public static string Summary(TrackPlan plan)
    {
        var audio = plan.Audio.Count switch { 0 => "No sound", 1 => "1 audio track", var n => $"{n} audio tracks" };
        var subs = plan.Subtitles.Count switch { 0 => "", 1 => ", 1 subtitle", var n => $", {n} subtitles" };
        return audio + subs + " kept";
    }

    /// <summary>The row's warning about tracks that won't be in the copy, or null when everything is kept.</summary>
    public static string? Warning(ProbeInfo p, TrackChoice? choice)
    {
        var plan = Plan(p, choice);
        var w = new List<string>();
        if (p.Audio.Count > 0 && plan.Audio.Count == 0) w.Add(MsgNoSound.TrimEnd('.'));
        else if (p.Audio.Count > 1 && plan.Audio.Count == 1) w.Add("Only one audio track is kept");
        else if (plan.Audio.Count < p.Audio.Count) w.Add($"{plan.Audio.Count} of {p.Audio.Count} audio tracks are kept");

        int picture = p.Subtitles.Count(s => !s.IsText);
        bool wantsSubs = (choice?.SubtitleIndexes.Count ?? 0) > 0 || plan.Subtitles.Count > 0;
        if (p.Subtitles.Count > 0 && !wantsSubs) w.Add("Subtitles are not kept");
        else if (picture > 0) w.Add($"{MsgPictureSubs} ({picture} dropped)");
        return w.Count == 0 ? null : string.Join(". ", w) + ".";
    }

    /// <summary>A file's track layout, to find files that take the same choice (episodes of a series): per track, in
    /// order, its type, text or picture for subtitles, language and channel count.</summary>
    public static string Signature(ProbeInfo p) =>
        string.Join("|", p.Audio.Select(a => $"a:{a.Language ?? "und"}:{a.Channels}")
            .Concat(p.Subtitles.Select(s => $"s:{(s.IsText ? "text" : "picture")}:{s.Language ?? "und"}")));

    /// <summary>Copies a choice made for <paramref name="from"/> to a file with the same signature, by each track's
    /// position within its type (stream numbers can differ between files).</summary>
    public static TrackChoice? CopyTo(TrackChoice choice, ProbeInfo from, ProbeInfo to)
    {
        if (Signature(from) != Signature(to)) return null;
        int[] Map<T>(IReadOnlyList<T> src, IReadOnlyList<T> dst, IEnumerable<int> idx, Func<T, int> index) =>
            idx.Select(i => src.Select(index).ToList().IndexOf(i)).Where(pos => pos >= 0).Select(pos => index(dst[pos])).ToArray();
        var audio = Map(from.Audio, to.Audio, choice.AudioIndexes, a => a.Index);
        var subs = Map(from.Subtitles, to.Subtitles, choice.SubtitleIndexes, s => s.Index);
        int? def = choice.DefaultAudioIndex is int d ? Map(from.Audio, to.Audio, [d], a => a.Index).Cast<int?>().FirstOrDefault() : null;
        return new TrackChoice(audio, def, subs);
    }

    /// <summary>Per output stream: language, title and flags written out (not left to ffmpeg's defaults). Exactly one
    /// audio track is marked default; subtitles keep their default and forced flags.</summary>
    public static List<string> StreamTags(TrackPlan plan)
    {
        var a = new List<string>();
        for (int i = 0; i < plan.Audio.Count; i++)
        {
            var t = plan.Audio[i];
            Tags(a, $"a:{i}", t.Language, t.Title);
            a.AddRange([$"-disposition:a:{i}", ReferenceEquals(t, plan.DefaultAudio) ? "default" : "0"]);
        }
        for (int i = 0; i < plan.Subtitles.Count; i++)
        {
            var s = plan.Subtitles[i];
            Tags(a, $"s:{i}", s.Language, s.Title);
            var flags = new List<string>();
            if (s.IsDefault) flags.Add("default");
            if (s.IsForced) flags.Add("forced");
            a.AddRange([$"-disposition:s:{i}", flags.Count == 0 ? "0" : string.Join("+", flags)]);
        }
        return a;
    }

    static void Tags(List<string> a, string spec, string? language, string? title)
    {
        if (!string.IsNullOrEmpty(language)) a.AddRange([$"-metadata:s:{spec}", "language=" + language]);
        // MP4 keeps a track title as "name"; many players show the handler name instead, so both are written.
        if (!string.IsNullOrEmpty(title)) a.AddRange([$"-metadata:s:{spec}", "title=" + title, $"-metadata:s:{spec}", "handler_name=" + title]);
    }

    /// <summary>"English · Director's commentary · AAC 5.1", for the Tracks dialog.</summary>
    public static string Describe(AudioTrack t) => string.Join(" · ", new[]
    {
        LanguageName(t.Language), t.Title, $"{t.Codec.ToUpperInvariant()} {Channels(t.Channels)}",
    }.Where(s => !string.IsNullOrEmpty(s)));

    public static string Describe(SubtitleTrack s) => string.Join(" · ", new[]
    {
        LanguageName(s.Language), s.Title, s.IsText ? SubFormat(s.Codec) : "Picture (" + SubFormat(s.Codec) + ")",
        s.IsForced ? "Forced" : null,
    }.Where(x => !string.IsNullOrEmpty(x)));

    static string Channels(int n) => n switch { 1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", _ => $"{n} channels" };

    static string SubFormat(string codec) => codec switch
    {
        "subrip" or "srt" => "SRT", "ass" or "ssa" => "ASS", "webvtt" => "WebVTT", "mov_text" => "MP4 text",
        "hdmv_pgs_subtitle" => "PGS", "dvd_subtitle" => "VobSub", "dvb_subtitle" => "DVB", _ => codec.ToUpperInvariant(),
    };

    /// <summary>"English" for "eng"; unknown or missing codes are shown as they are, or "Unknown language".</summary>
    public static string LanguageName(string? code)
    {
        if (string.IsNullOrEmpty(code) || code == "und") return "Unknown language";
        try
        {
            foreach (var c in CultureInfo.GetCultures(CultureTypes.NeutralCultures))
                if (string.Equals(c.ThreeLetterISOLanguageName, code, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.TwoLetterISOLanguageName, code, StringComparison.OrdinalIgnoreCase))
                    return c.EnglishName;
        }
        catch (CultureNotFoundException) { }
        return code;
    }
}
