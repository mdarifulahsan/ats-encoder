using System.Diagnostics;
using System.Globalization;

namespace AtsEncoder.Core;

/// <summary>Plays the original and the copy in step. One ffmpeg process decodes both files and
/// joins each pair of frames into one picture, so the two can't drift apart as two players would. Pictures only.</summary>
public static class PairPlayback
{
    /// <summary>Playback picture size: the original's shape within 1280×720 (720×1280 upright), never enlarged.
    /// The copy is scaled to the same size.</summary>
    public static (int W, int H) Size(ProbeInfo original)
    {
        double w = Math.Max(2, original.Width), h = Math.Max(2, original.Height);
        double scale = Math.Min(1, Math.Min(1280 / Math.Max(w, h), 720 / Math.Min(w, h)));
        return (Math.Max(2, (int)Math.Round(w * scale / 2) * 2), Math.Max(2, (int)Math.Round(h * scale / 2) * 2));
    }

    /// <summary>The original's frame rate, halved (or less) above 31 a second to keep the data between the programs small.</summary>
    public static double Rate(ProbeInfo original)
    {
        double fps = original.AvgFps > 0 ? original.AvgFps : 30;
        return fps / Math.Ceiling(fps / 31);
    }

    public static string[] Args(string original, ProbeInfo po, string copy, ProbeInfo pc, double seconds)
    {
        var (w, h) = Size(po);
        string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        string Side(int i) => $"[{i}:v:0]scale={w}:{h},setsar=1,fps={N(Rate(po))}:start_time=0,format=bgr0[v{i}]";
        // Decoded on the processor: copying frames back from the graphics chip measured slower (4K60 pair: 9.2 s against 6.1 s).
        return
        [
            "-hide_banner", "-loglevel", "error", "-nostdin",
            "-seek_timestamp", "1", "-ss", N(po.VideoStartSec + seconds), "-i", original,
            "-seek_timestamp", "1", "-ss", N(pc.VideoStartSec + seconds), "-i", copy,
            // Original above copy: each picture is then one unbroken block of the frame's bytes.
            "-filter_complex", $"{Side(0)};{Side(1)};[v0][v1]vstack=shortest=1[out]",
            "-map", "[out]", "-f", "rawvideo", "-pix_fmt", "bgr0", "pipe:1",
        ];
    }

    /// <summary>Plays from <paramref name="seconds"/> at normal speed until the end or until cancelled. Gives
    /// <paramref name="show"/> the moment and both pictures (32-bit BGRX, the original first), and waits for it before
    /// reusing the buffer. Late pictures are skipped; a computer that can't keep up at all plays slower, still in step.
    /// Returns the number of frames read.</summary>
    public static async Task<int> RunAsync(Tools tools, string original, ProbeInfo po, string copy, ProbeInfo pc, double seconds,
        Func<double, byte[], Task> show, CancellationToken ct)
    {
        var (w, h) = Size(po);
        double frame = 1 / Rate(po);
        var buffer = new byte[w * h * 4 * 2];
        var psi = new ProcessStartInfo(tools.Ffmpeg)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in Args(original, po, copy, pc, seconds)) psi.ArgumentList.Add(a);

        ct.ThrowIfCancellationRequested();
        using var p = new Process { StartInfo = psi };
        string lastError = "";
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) lastError = e.Data; };
        p.Start();
        KillOnCloseJob.Assign(p);
        p.BeginErrorReadLine();
        int n = 0;
        // Killing closes the pipe, which also ends a read that is waiting.
        using (ct.Register(() => Kill(p)))
        {
            try
            {
                var stream = p.StandardOutput.BaseStream;
                var clock = new Stopwatch();
                double behindBase = 0; // seconds given up because decoding can't keep up
                int skipped = 0;
                while (await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false) == buffer.Length)
                {
                    clock.Start(); // at the first frame, so starting ffmpeg doesn't count
                    double late = clock.Elapsed.TotalSeconds - behindBase - n * frame;
                    if (late < 0) await Task.Delay(TimeSpan.FromSeconds(-late), ct).ConfigureAwait(false);
                    if (late > 0.5) behindBase += late;
                    if (late > frame && skipped < 4) skipped++;
                    else
                    {
                        skipped = 0;
                        await show(seconds + n * frame, buffer).ConfigureAwait(false);
                    }
                    n++;
                }
            }
            catch (IOException) when (ct.IsCancellationRequested) { }
            finally { Kill(p); }
        }
        ct.ThrowIfCancellationRequested();
        if (lastError.Length > 0) Log.Write($"Compare playback: {lastError}");
        return n;
    }

    static void Kill(Process p)
    {
        try { p.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
