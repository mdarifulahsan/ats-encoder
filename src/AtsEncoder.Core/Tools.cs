namespace AtsEncoder.Core;

/// <summary>Paths of the bundled ffmpeg and ffprobe. A copy found on PATH is never used.</summary>
public sealed class Tools
{
    public required string Ffmpeg { get; init; }
    public required string Ffprobe { get; init; }

    public static Tools Bundled()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "ffmpeg");
        return new Tools { Ffmpeg = Path.Combine(dir, "ffmpeg.exe"), Ffprobe = Path.Combine(dir, "ffprobe.exe") };
    }

    public bool Exist => File.Exists(Ffmpeg) && File.Exists(Ffprobe);
}
