using AtsEncoder.Core;

namespace AtsEncoder.App;

/// <summary>Whether this computer can compress on its graphics chip (Intel Quick Sync), found by a test encode at start.</summary>
public static class GraphicsChip
{
    /// <summary>Null while the test runs.</summary>
    public static bool? Available { get; private set; }

    public static event Action? Changed;

    public static async Task DetectAsync(FfmpegEngine engine)
    {
        bool ok = await engine.QuickSyncWorksAsync(CancellationToken.None);
        Available = ok;
        Log.Write(ok ? "Graphics chip (Intel Quick Sync) available." : "Graphics chip encoding not available.");
        Changed?.Invoke();
    }

    /// <summary>The encoder new jobs use: the graphics chip when the setting is on and the chip works.</summary>
    public static VideoEncoder Current =>
        AppSettings.Current.UseGraphicsChip && Available == true ? VideoEncoder.QuickSync : VideoEncoder.Processor;
}
