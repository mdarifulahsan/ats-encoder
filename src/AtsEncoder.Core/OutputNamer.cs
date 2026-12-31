using System.Text.RegularExpressions;

namespace AtsEncoder.Core;

/// <summary>Output names: "&lt;name&gt; - ats-max.mp4", then " (2)", " (3)" and so on. Never overwrites.</summary>
public static partial class OutputNamer
{
    public const string PartSuffix = ".part.mp4";
    public const string FallbackSuffix = ".fallback.part.mp4";

    public static string FileName(string sourcePath, Quality q, int n = 1) =>
        Path.GetFileNameWithoutExtension(sourcePath) + $" - ats-{q.Key()}" + (n > 1 ? $" ({n})" : "") + ".mp4";

    /// <summary>The first name in the folder that is free, with its temporary and fallback names free too.</summary>
    public static string FreePath(string folder, string sourcePath, Quality q, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        for (int n = 1; ; n++)
        {
            var path = Path.Combine(folder, FileName(sourcePath, q, n));
            if (!exists(path) && !exists(path + PartSuffix) && !exists(path + FallbackSuffix)) return path;
        }
    }

    /// <summary>Does this file name look like one of our outputs? Only a hint: whether a file is ours is decided by the
    /// tag inside it (<see cref="ProbeInfo.AtsTag"/>), which also catches renamed outputs.</summary>
    public static bool LooksLikeOwnOutput(string path) => OwnNameRegex().IsMatch(Path.GetFileName(path));

    /// <summary>Is this the tag the app writes into its outputs (FfmpegArgs)? Copies made before the app was renamed
    /// carry "Easy Video Encoder ..." and are ours too.</summary>
    public static bool IsOwnTag(string tag) =>
        tag.StartsWith(BuildInfo.ProductName + " ", StringComparison.Ordinal) || tag.StartsWith("Easy Video Encoder ", StringComparison.Ordinal);

    /// <summary>The message for a file that ATS Encoder already compressed, read from the tag inside it
    /// ("ATS Encoder 1.0.0; quality=max"). Names the original when it is still next to the copy.</summary>
    public static string AlreadyEncodedMessage(string path, string? tag)
    {
        var m = tag is null ? null : TagQualityRegex().Match(tag);
        var q = m is { Success: true } ? Qualities.FromKey(m.Groups[1].Value) : null;
        var original = FindOriginal(path);
        // The action comes first: the row's second line is short and shows only the start.
        var action = original is null ? "Compress the original video instead." : $"Compress the original instead: {Path.GetFileName(original)}.";
        var made = q is Quality mq ? $"ATS Encoder already made this copy at {mq.DisplayName()} quality." : "ATS Encoder already made this copy.";
        return $"{action} {made} Compressing it again would lose quality and save little.";
    }

    /// <summary>The original next to an output named "&lt;name&gt; - ats-max.mp4": "&lt;name&gt;" with any video extension.</summary>
    public static string? FindOriginal(string outputPath)
    {
        var name = Path.GetFileName(outputPath);
        var m = OwnNameRegex().Match(name);
        if (!m.Success) return null;
        var stem = name[..m.Index];
        var folder = Path.GetDirectoryName(outputPath) ?? "";
        foreach (var ext in VideoExtensions)
        {
            var candidate = Path.Combine(folder, stem + ext);
            if (!string.Equals(candidate, outputPath, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate)) return candidate;
        }
        return null;
    }

    [GeneratedRegex(@"quality=(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex TagQualityRegex();

    public static readonly string[] VideoExtensions = [".mp4", ".mov", ".m4v", ".mkv"];

    public static bool IsVideo(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Moves the finished temporary file to a free final name, picking the next number if a file appeared meanwhile.</summary>
    /// <param name="ownTemps">This job's own temporary files, which must not block their own final name.</param>
    public static string Deliver(string tempPath, string folder, string sourcePath, Quality q, IEnumerable<string>? ownTemps = null)
    {
        var ignore = new HashSet<string>(ownTemps ?? [], StringComparer.OrdinalIgnoreCase) { tempPath };
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            var final = FreePath(folder, sourcePath, q, p => !ignore.Contains(p) && File.Exists(p));
            try
            {
                File.Move(tempPath, final, overwrite: false);
                return final;
            }
            catch (IOException) when (File.Exists(final)) { /* taken between check and move: try the next number */ }
        }
        throw new IOException("No free output name.");
    }

    [GeneratedRegex(@" - ats-(max|high|balanced|smallest)( \(\d+\))?\.mp4$", RegexOptions.IgnoreCase)]
    private static partial Regex OwnNameRegex();
}
