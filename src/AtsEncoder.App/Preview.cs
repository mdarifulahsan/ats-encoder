using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AtsEncoder.Core;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace AtsEncoder.App;

/// <summary>The small player at the top of the details panel. Shows a still from ffmpeg until
/// Play, then plays with LibVLC. VLC draws each frame into memory and the frame is copied into a WPF bitmap, so the
/// picture is an ordinary WPF image: no separate video window, which would sit on top of the app's own drawing.
/// LibVLC is only called from the UI thread; its events and frames are passed back with BeginInvoke, never Invoke,
/// because Stop() waits for VLC's threads and an Invoke from one of them would deadlock.</summary>
public sealed class Preview : INotifyPropertyChanged, IDisposable
{
    /// <summary>Largest side of the decoded picture in pixels: sharp in the panel at 200% display scaling.</summary>
    const int VideoBox = 720;
    const int StillBox = 640;
    const int StillCacheSize = 40;

    readonly FfmpegEngine _engine;
    readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    public event PropertyChangedEventHandler? PropertyChanged;

    public Preview(FfmpegEngine engine) => _engine = engine;

    // ---------------- What is shown ----------------

    JobRow? _row;
    bool _compressed;
    bool _rowHadOutput;
    bool _stillWithoutDuration;
    string? _stillPath;
    CancellationTokenSource? _stillCts;
    readonly Dictionary<string, ImageSource?> _stills = [];

    public JobRow? Row => _row;
    /// <summary>The file being previewed: the compressed copy when chosen and still on disk, otherwise the original.</summary>
    public string? FilePath => _row is null ? null : _compressed && _row.HasOutput ? _row.Job.OutputPath : _row.Job.SourcePath;
    public bool HasOutput => _row?.HasOutput == true;


    ImageSource? _still;
    public ImageSource? Still { get => _still; private set { _still = value; Raise(); Raise(nameof(NoPicture)); } }

    bool _loadingStill;
    public bool LoadingStill { get => _loadingStill; private set { _loadingStill = value; Raise(); Raise(nameof(NoPicture)); } }
    /// <summary>No still and nothing playing: the panel shows a plain dark box with the play button.</summary>
    public bool NoPicture => Still is null && !LoadingStill && !ShowVideo;

    string? _problem;
    /// <summary>Why the preview can't play this file, shown over the picture with "Open in player".</summary>
    public string? Problem { get => _problem; private set { _problem = value; Raise(); Raise(nameof(HasProblem)); Raise(nameof(ShowBigPlay)); } }
    public bool HasProblem => _problem is not null;

    /// <summary>Called when the selection changes. Stops whatever was playing.</summary>
    public void Show(JobRow? row)
    {
        if (row == _row) return;
        if (_row is not null) _row.PropertyChanged -= OnRowChanged;
        StopPlayback();
        _row = row;
        _rowHadOutput = row?.HasOutput == true;
        // A finished row opens on its result; Compare shows the original next to it.
        _compressed = _rowHadOutput;
        if (row is not null) row.PropertyChanged += OnRowChanged;
        Problem = null;
        RaiseSource();
        LoadStill();
    }

    /// <summary>Selects a row and plays it: the compressed copy when <paramref name="compressed"/> is true.</summary>
    public void Play(JobRow row, bool? compressed = null)
    {
        Show(row);
        if (compressed is bool c && c != _compressed) SetSource(c);
        if (!IsPlaying) TogglePlay();
    }

    void SetSource(bool compressed)
    {
        if (compressed == _compressed || (compressed && !HasOutput)) { RaiseSource(); return; }
        _compressed = compressed;
        Problem = null;
        RaiseSource();
        // Switching while a video is open carries on at the same moment, so the two can be compared.
        if (_mediaPath is not null && !_ended && FilePath is string path)
        {
            bool wasPlaying = IsPlaying;
            StartMedia(path, _timeMs / 1000.0, pauseOnFirstFrame: !wasPlaying);
            LoadStill(); // ready behind the video if the new file can't be played
        }
        else
        {
            StopPlayback();
            LoadStill();
        }
    }

    void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("" or null or nameof(JobRow.HasOutput))) return;
        // Selected while still being read: the still came from the first frame (often black); now that the
        // length is known, take it from 10% in.
        if (_stillWithoutDuration && _row?.Job.Probe is not null && _mediaPath is null)
        {
            Duration = _row.Job.Probe.DurationSec;
            UpdateTime();
            LoadStill();
        }
        bool has = _row?.HasOutput == true;
        if (has == _rowHadOutput) return;
        _rowHadOutput = has;
        if (has && _mediaPath is null) { _compressed = true; RaiseSource(); LoadStill(); return; } // just finished
        if (!has && _compressed) { _compressed = false; StopPlayback(); LoadStill(); } // "Try smaller" started again
        RaiseSource();
    }

    void RaiseSource()
    {
        Raise(nameof(Row)); Raise(nameof(FilePath)); Raise(nameof(HasOutput));
        Raise(nameof(ShowBigPlay));
        Duration = _row?.Job.Probe?.DurationSec ?? 0;
        UpdateTime();
    }

    async void LoadStill()
    {
        _stillCts?.Cancel();
        var path = FilePath;
        if (path is null || !File.Exists(path)) { Still = null; _stillPath = null; LoadingStill = false; return; }
        var fi = new FileInfo(path);
        double duration = _row?.Job.Probe?.DurationSec ?? 0;
        _stillWithoutDuration = duration <= 0;
        var key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{duration}";
        if (_stills.TryGetValue(key, out var cached)) { Still = cached; _stillPath = path; LoadingStill = false; return; }

        var cts = _stillCts = new CancellationTokenSource();
        if (_stillPath != path) Still = null; // a refresh of the same file keeps the old still until the new one is ready
        LoadingStill = true;
        byte[]? bytes = null;
        try { bytes = await _engine.ThumbnailAsync(path, duration, StillBox, cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"Thumbnail error for {path}: {ex.Message}");
        }
        if (cts.IsCancellationRequested) return;

        ImageSource? image = null;
        if (bytes is not null)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                image = bmp;
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException) { Log.Write($"Thumbnail unreadable for {path}: {ex.Message}"); }
        }
        if (_stills.Count >= StillCacheSize) _stills.Clear();
        _stills[key] = image;
        Still = image;
        _stillPath = path;
        LoadingStill = false;
    }

    // ---------------- Playback state ----------------

    bool _playing;
    public bool IsPlaying { get => _playing; private set { _playing = value; Raise(); Raise(nameof(ShowBigPlay)); Raise(nameof(PlayGlyph)); Raise(nameof(PlayTip)); } }
    /// <summary>The large play button over the picture: whenever nothing is playing.</summary>
    public bool ShowBigPlay => !_playing && !HasProblem && !_starting && _row is not null;

    bool _starting;
    /// <summary>Play was pressed while LibVLC is still loading. Only slow (about 10 s) the first time after
    /// installing, while Windows scans the player's files; <see cref="WarmUp"/> usually gets that done first.</summary>
    public bool Starting { get => _starting; private set { _starting = value; Raise(); Raise(nameof(ShowBigPlay)); } }

    /// <summary>Where a comparison opens: the moment playing or paused at, else 10% in, where the still comes from.</summary>
    public double CompareMoment => _mediaPath is not null && !_ended ? _timeMs / 1000.0 : Duration * 0.1;

    public void Pause()
    {
        if (IsPlaying) TogglePlay();
    }

    /// <summary>Loads LibVLC in the background, so the first Play doesn't wait for it.</summary>
    public void WarmUp() => _ = EnsureVlcAsync();
    public string PlayGlyph => _playing ? Icon.Pause : Icon.Play;
    public string PlayTip => _playing ? "Pause (Space)" : "Play (Space)";

    bool _showVideo;
    /// <summary>True once a frame has been drawn; until then the still is shown.</summary>
    public bool ShowVideo { get => _showVideo; private set { _showVideo = value; Raise(); Raise(nameof(NoPicture)); } }

    WriteableBitmap? _video;
    public WriteableBitmap? Video { get => _video; private set { _video = value; Raise(); } }

    bool _muted;
    public bool IsMuted
    {
        get => _muted;
        set { _muted = value; if (_player is not null) _player.Mute = value; Raise(); Raise(nameof(MuteGlyph)); }
    }
    public string MuteGlyph => _muted ? Icon.Mute : Icon.Volume;

    double _position;
    /// <summary>0–1, for the seek bar.</summary>
    public double Position { get => _position; private set { _position = value; Raise(); } }
    public double Duration { get; private set; }

    string _timeText = "";
    public string TimeText { get => _timeText; private set { _timeText = value; Raise(); } }

    /// <summary>True while the user drags the seek bar, so the player's own updates don't fight the drag.</summary>
    public bool Scrubbing { get; set; }

    long _timeMs;
    bool _ended;
    string? _mediaPath;
    bool _pauseOnFirstFrame;

    void UpdateTime()
    {
        double len = Duration;
        double t = _timeMs / 1000.0;
        if (!Scrubbing) Position = len > 0 ? Math.Clamp(t / len, 0, 1) : 0;
        TimeText = len > 0 ? $"{Units.Clock(t)} / {Units.Clock(len)}" : "";
    }

    // ---------------- Commands ----------------

    public async void TogglePlay()
    {
        if (_row is null || Starting) return;
        if (IsPlaying) { _player?.SetPause(true); return; }
        var path = FilePath;
        if (path is null) return;
        if (!File.Exists(path)) { Problem = "This file is no longer there. It may have been moved or deleted."; return; }
        bool ok;
        Starting = _player is null;
        try { ok = await EnsureVlcAsync(); }
        finally { Starting = false; }
        if (!ok)
        {
            Problem = "The preview player couldn't start. Use Open in player instead.";
            return;
        }
        if (FilePath != path) return; // the selection moved while the player was starting
        if (_mediaPath == path && !_ended) _player!.SetPause(false);
        else StartMedia(path, _ended ? 0 : _timeMs / 1000.0, pauseOnFirstFrame: false);
    }

    /// <summary>Jumps to a point, 0–1. While dragging (<paramref name="final"/> false) only an open video follows;
    /// letting go on a video that isn't open starts it from there.</summary>
    public void Seek(double fraction, bool final)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        _timeMs = (long)(fraction * Duration * 1000);
        UpdateTime();
        if (_player is null || FilePath is not string path) return;
        if (!final && (_mediaPath != path || _ended)) return;
        if (_mediaPath == path && !_ended) _player.Position = (float)fraction;
        else StartMedia(path, fraction * Duration, pauseOnFirstFrame: !IsPlaying && _mediaPath is not null);
    }

    void StartMedia(string path, double startSec, bool pauseOnFirstFrame)
    {
        if (_player is null || _vlc is null) return;
        _player.Stop();
        _media?.Dispose();
        _media = new Media(_vlc, path, FromType.FromPath);
        if (startSec > 0.5 && (Duration <= 0 || startSec < Duration - 0.5))
            _media.AddOption(":start-time=" + startSec.ToString("0.###", CultureInfo.InvariantCulture));
        _mediaPath = path;
        _ended = false;
        _pauseOnFirstFrame = pauseOnFirstFrame;
        Problem = null;
        _player.Play(_media);
    }

    /// <summary>Stops and closes the file, back to the still.</summary>
    public void StopPlayback()
    {
        if (_player is not null && _mediaPath is not null) _player.Stop();
        _media?.Dispose();
        _media = null;
        _mediaPath = null;
        _ended = false;
        _pauseOnFirstFrame = false;
        _timeMs = 0;
        IsPlaying = false;
        ShowVideo = false;
        UpdateTime();
    }

    // ---------------- LibVLC ----------------

    static Task<LibVLC?>? _vlcStart;
    LibVLC? _vlc;
    MediaPlayer? _player;
    Media? _media;

    // Kept in fields so the garbage collector doesn't free them while VLC still calls them.
    MediaPlayer.LibVLCVideoFormatCb? _formatCb;
    MediaPlayer.LibVLCVideoCleanupCb? _cleanupCb;
    MediaPlayer.LibVLCVideoLockCb? _lockCb;
    MediaPlayer.LibVLCVideoDisplayCb? _displayCb;

    async Task<bool> EnsureVlcAsync()
    {
        if (_player is not null) return true;
        _vlcStart ??= Task.Run(StartVlc);
        var vlc = await _vlcStart;
        if (vlc is null) return false;
        if (_player is not null) return true;
        _vlc = vlc;
        var p = new MediaPlayer(vlc);
        _formatCb = OnFormat;
        _cleanupCb = OnCleanup;
        _lockCb = OnLock;
        _displayCb = OnDisplay;
        p.SetVideoFormatCallbacks(_formatCb, _cleanupCb);
        p.SetVideoCallbacks(_lockCb, null, _displayCb);
        p.Playing += (_, _) => Post(() =>
        {
            IsPlaying = true;
            _player!.Mute = _muted; // VLC forgets mute until the audio output exists
        });
        p.Paused += (_, _) => Post(() => IsPlaying = false);
        p.Stopped += (_, _) => Post(() => IsPlaying = false);
        p.EndReached += (_, _) => Post(() => { IsPlaying = false; _ended = true; _timeMs = (long)(Duration * 1000); UpdateTime(); });
        p.EncounteredError += (_, _) => Post(() =>
        {
            Log.Write($"Preview could not play {_mediaPath}");
            IsPlaying = false;
            ShowVideo = false;
            _mediaPath = null;
            Problem = "This video can't be played in the preview. Use Open in player instead.";
        });
        p.TimeChanged += (_, e) => { var t = e.Time; Post(() => { if (_mediaPath is not null) { _timeMs = t; UpdateTime(); } }); };
        p.LengthChanged += (_, e) => { var l = e.Length; Post(() => { if (l > 0) { Duration = l / 1000.0; UpdateTime(); } }); };
        _player = p;
        return true;
    }

    static LibVLC? StartVlc()
    {
        try
        {
            LibVLCSharp.Shared.Core.Initialize(Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64"));
            // No title, on-screen display or subtitles drawn into the picture; no Lua scripts.
            return new LibVLC("--no-video-title-show", "--no-osd", "--no-spu", "--no-sub-autodetect-file",
                "--no-snapshot-preview", "--no-stats", "--no-lua", "--quiet");
        }
        catch (Exception e)
        {
            Log.Write($"LibVLC could not start: {e.Message}");
            return null;
        }
    }

    void Post(Action a) => _ui.BeginInvoke(a);

    // ---------------- Frames (VLC's video thread) ----------------

    readonly object _frameLock = new();
    IntPtr _buffer;
    byte[]? _frame;
    int _frameWidth, _frameHeight;
    bool _frameReady;
    int _renderQueued;

    /// <summary>VLC asks what to draw into: 32-bit BGRX, scaled down to fit <see cref="VideoBox"/>. VLC scales
    /// and applies the rotation flag itself.</summary>
    uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height, ref uint pitches, ref uint lines)
    {
        if (width == 0 || height == 0) return 0;
        double scale = Math.Min(1, Math.Min(VideoBox / (double)width, VideoBox / (double)height));
        // Rows a multiple of 32 bytes, as VLC asks; an even height for the chroma conversion.
        uint w = Math.Max(16u, (uint)(width * scale) & ~7u);
        uint h = Math.Max(2u, (uint)(height * scale) & ~1u);
        Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
        width = w; height = h; pitches = w * 4; lines = h;
        lock (_frameLock)
        {
            FreeBuffer();
            _frameWidth = (int)w;
            _frameHeight = (int)h;
            _buffer = Marshal.AllocHGlobal((int)(w * 4 * h));
            _frame = new byte[w * 4 * h];
            _frameReady = false;
        }
        return 1;
    }

    void OnCleanup(ref IntPtr opaque)
    {
        lock (_frameLock) FreeBuffer();
    }

    void FreeBuffer()
    {
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
        _buffer = IntPtr.Zero;
    }

    IntPtr OnLock(IntPtr opaque, IntPtr planes)
    {
        Marshal.WriteIntPtr(planes, _buffer);
        return IntPtr.Zero;
    }

    void OnDisplay(IntPtr opaque, IntPtr picture)
    {
        lock (_frameLock)
        {
            if (_buffer == IntPtr.Zero || _frame is null) return;
            Marshal.Copy(_buffer, _frame, 0, _frame.Length);
            _frameReady = true;
        }
        // One pending redraw at a time: if the UI is busy, frames are dropped rather than queued.
        if (Interlocked.Exchange(ref _renderQueued, 1) == 0) _ui.BeginInvoke(DispatcherPriority.Render, RenderFrame);
    }

    void RenderFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        if (_mediaPath is null) return; // stopped since the frame arrived
        lock (_frameLock)
        {
            if (!_frameReady || _frame is null) return;
            if (_video is null || _video.PixelWidth != _frameWidth || _video.PixelHeight != _frameHeight)
                Video = new WriteableBitmap(_frameWidth, _frameHeight, 96, 96, PixelFormats.Bgr32, null);
            _video!.WritePixels(new Int32Rect(0, 0, _frameWidth, _frameHeight), _frame, _frameWidth * 4, 0);
            _frameReady = false;
        }
        ShowVideo = true;
        if (_pauseOnFirstFrame) { _pauseOnFirstFrame = false; _player?.SetPause(true); }
    }

    public void Dispose()
    {
        if (_row is not null) _row.PropertyChanged -= OnRowChanged;
        _stillCts?.Cancel();
        try
        {
            _player?.Stop();
            _media?.Dispose();
            _player?.Dispose();
        }
        catch (Exception e) { Log.Write($"Preview shutdown: {e.Message}"); }
        // The shared LibVLC instance is left to the process exit: disposing it while VLC threads wind down can hang.
    }

    void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
