using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AtsEncoder.Core;

namespace AtsEncoder.App;

/// <summary>
/// Before/after comparison at full size. Both pictures are exact frames from
/// ffmpeg at the same moment, not the player's scaled and filtered picture. Four views: a line to drag between the two,
/// side by side, switching, or only the differences. All keep the zoom and the spot in view; at 100% one video pixel is one screen pixel at any display scaling.
/// Play shows both videos in step at a reduced size; pausing brings back the exact frames.
/// Files are only read, never locked for writing.
/// </summary>
public partial class CompareWindow : Window
{
    const int CacheSize = 12;

    readonly FfmpegEngine _engine;
    readonly string _original, _copy;
    readonly string _copyLabel;
    readonly double? _ssim;
    readonly Dictionary<long, (BitmapSource? Original, BitmapSource? Copy)> _cache = [];
    readonly DispatcherTimer _seekDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    ProbeInfo? _po, _pc;
    double _t, _frame = 1 / 30.0;
    bool _showCopy = true, _settingSlider, _closed;
    BitmapSource? _bo, _bc;
    CancellationTokenSource? _cts;

    /// <param name="startSeconds">The moment to open at, from the start of the video.</param>
    /// <param name="copyLabel">What the copy is, for the badge: "Compressed · High".</param>
    public CompareWindow(FfmpegEngine engine, string original, string copy, double startSeconds, string copyLabel, double? ssim)
    {
        InitializeComponent();
        _engine = engine;
        _original = original;
        _copy = copy;
        _copyLabel = copyLabel;
        _ssim = ssim;
        _t = Math.Max(0, startSeconds);
        Title = $"Compare · {Path.GetFileName(original)}";
        SizesText.Text = Sizes();
        _seekDelay.Tick += (_, _) => OnSeekRested();
        Loaded += async (_, _) => await OpenAsync();
        Closed += (_, _) => { _closed = true; _seekDelay.Stop(); _cts?.Cancel(); _play?.Cancel(); };
        ApplyMode();
    }

    string _originalSize = "", _copySize = "";

    /// <summary>The sizes go on the badges; the toolbar says how much smaller the copy is.</summary>
    string Sizes()
    {
        try
        {
            long a = new FileInfo(_original).Length, b = new FileInfo(_copy).Length;
            _originalSize = " · " + Units.Size(a);
            _copySize = " · " + Units.Size(b);
            var text = a > 0 && b < a ? $"{Math.Round((1 - b / (double)a) * 100).ToString(CultureInfo.CurrentCulture)}% smaller" : "";
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    async Task OpenAsync()
    {
        Status.Text = "Reading the videos…";
        try
        {
            var ro = _engine.ProbeAsync(_original, CancellationToken.None);
            var rc = _engine.ProbeAsync(_copy, CancellationToken.None);
            _po = (await ro).Info;
            _pc = (await rc).Info;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"Compare: probe failed: {e.Message}");
        }
        if (_closed) return;
        if (_po is null || _pc is null)
        {
            Status.Text = _po is null ? "The original can't be read. It may have been moved or deleted." : "The compressed copy can't be read. It may have been moved or deleted.";
            return;
        }
        if (_po.AvgFps > 0) _frame = 1 / _po.AvgFps;
        _settingSlider = true;
        Seek.Maximum = Math.Max(0.001, _po.DurationSec);
        Seek.SmallChange = _frame;
        Seek.LargeChange = 1;
        _t = Math.Min(_t, _po.DurationSec);
        Seek.Value = _t;
        _settingSlider = false;
        await LoadAsync();
    }

    // ---------------- The moment ----------------

    void MoveTo(double t, bool now)
    {
        if (_po is null) return;
        HoldPlayback();
        _t = Math.Clamp(t, 0, _po.DurationSec);
        _settingSlider = true;
        Seek.Value = _t;
        _settingSlider = false;
        UpdateTime();
        _seekDelay.Stop();
        if (now) _ = LoadAsync(); else _seekDelay.Start();
    }

    void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_settingSlider || _po is null) return;
        HoldPlayback();
        _t = e.NewValue;
        UpdateTime();
        _seekDelay.Stop();
        _seekDelay.Start(); // dragging: load once it rests
    }

    void OnBackFrame(object sender, RoutedEventArgs e) => StepFrame(-1);
    void OnForwardFrame(object sender, RoutedEventArgs e) => StepFrame(1);
    void OnBackSecond(object sender, RoutedEventArgs e) => MoveTo(_t - 1, now: false);
    void OnForwardSecond(object sender, RoutedEventArgs e) => MoveTo(_t + 1, now: false);

    /// <summary>Stepping frame by frame is for looking closely, so it pauses.</summary>
    void StepFrame(int by)
    {
        StopPlayback();
        MoveTo(_t + by * _frame, now: false);
    }

    void OnSeekRested()
    {
        // Still holding the seek bar during playback: carry on when it is let go.
        if (_resume && Seek.IsMouseCaptureWithin) return;
        _seekDelay.Stop();
        if (_resume) StartPlayback(); else _ = LoadAsync();
    }

    // ---------------- Playing ----------------

    CancellationTokenSource? _play; // set while the videos are running
    bool _resume;                   // playing, but waiting for a seek to settle
    WriteableBitmap? _vo, _vc;      // the moving pictures; they stay up after a pause until the exact frames are ready
    bool Playing => _play is not null || _resume;

    void OnPlay(object sender, RoutedEventArgs e) => TogglePlay();

    void TogglePlay()
    {
        if (Playing)
        {
            StopPlayback();
            _seekDelay.Stop();
            _ = LoadAsync();
        }
        else StartPlayback();
    }

    /// <summary>Stops the pictures for a seek; <see cref="OnSeekRested"/> starts them again at the new moment.</summary>
    void HoldPlayback()
    {
        if (_play is null) return;
        _play.Cancel();
        _play = null;
        _resume = true;
    }

    void StopPlayback()
    {
        _play?.Cancel();
        _play = null;
        _resume = false;
        UpdatePlayButton();
    }

    void UpdatePlayButton()
    {
        PlayButton.Content = Playing ? "Pause" : "Play";
        AtsEncoder.App.Icon.SetGlyph(PlayButton, Playing ? AtsEncoder.App.Icon.Pause : AtsEncoder.App.Icon.Play);
        UpdateHint();
    }

    async void StartPlayback()
    {
        _resume = false;
        if (_closed || _po is null || _pc is null || _bo is null || _bc is null) { UpdatePlayButton(); return; }
        _seekDelay.Stop();
        _cts?.Cancel(); // a still that is loading is no longer wanted
        if (_t >= _po.DurationSec - _frame * 2) _t = 0; // at the end: play again from the start
        var play = _play = new CancellationTokenSource();
        UpdatePlayButton();
        UpdateTime();
        int frames = 0;
        try
        {
            var (w, h) = PairPlayback.Size(_po);
            double from = _t;
            frames = await Task.Run(() => _engine.PlayPairAsync(_original, _po, _copy, _pc, from,
                (t, pixels) =>
                {
                    var d = MovingDifference(pixels);
                    return Dispatcher.InvokeAsync(() => { if (_play == play) ShowMoving(t, pixels, w, h, d); }, DispatcherPriority.Render).Task;
                }, play.Token));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"Compare: playback failed: {e.Message}");
        }
        if (_play != play || _closed) return;
        StopPlayback(); // reached the end
        await LoadAsync();
        if (frames == 0 && !_closed && !Playing) Status.Text = "These videos can't be played here. The frames can still be compared one by one.";
    }

    void ShowMoving(double t, byte[] pixels, int w, int h, PictureDifference? difference)
    {
        bool first = _vo is null;
        _vo ??= new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        _vc ??= new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        var all = new Int32Rect(0, 0, w, h);
        _vo.WritePixels(all, pixels, w * 4, 0);
        _vc.WritePixels(all, pixels, w * 4, w * h * 4);
        ShowMovingDifference(difference, w, h);
        _t = Math.Min(t, _po!.DurationSec);
        _settingSlider = true;
        Seek.Value = _t;
        _settingSlider = false;
        UpdateTime();
        SetOpacity(1);
        if (first) { ShowPictures(); ApplyZoom(null); }
        else Status.Text = "";
    }

    void UpdateTime() =>
        TimeText.Text = $"{Clock(_t, true)} / {Clock(_po?.DurationSec ?? 0, false)}";

    static string Clock(double sec, bool hundredths)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, sec));
        var s = t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        return hundredths ? s + "." + (t.Milliseconds / 10).ToString("00", CultureInfo.InvariantCulture) : s;
    }

    /// <summary>Both frames at the current moment, from the cache or from ffmpeg (side by side, so switching is instant).</summary>
    async Task LoadAsync()
    {
        if (_po is null || _pc is null || _closed) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        long key = (long)Math.Round(_t * 1000);
        UpdateTime();
        if (!_cache.TryGetValue(key, out var pair))
        {
            if (_vo is null) // after a pause the moving picture is already at this moment
            {
                Status.Text = "Loading the frames…";
                SetOpacity(0.5); // the previous moment stays visible until the new one is ready
            }
            try
            {
                var o = _engine.ExactFrameAsync(_original, _po, _t, cts.Token);
                var c = _engine.ExactFrameAsync(_copy, _pc, _t, cts.Token);
                pair = (Decode(await o), Decode(await c));
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log.Write($"Compare: frame failed: {e.Message}");
                pair = (null, null);
            }
            if (cts.IsCancellationRequested || _closed) return;
            if (_cache.Count >= CacheSize) _cache.Clear();
            _cache[key] = pair;
        }
        (_bo, _bc) = pair;
        bool wasMoving = _vo is not null;
        _vo = _vc = _vd = null;
        SetOpacity(1);
        ShowPictures();
        if (wasMoving) ApplyZoom(null); // back to unsmoothed pixels
    }

    static BitmapSource? Decode(byte[]? png)
    {
        if (png is null) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or IOException) { return null; }
    }

    // ---------------- Slider, side by side, or switching ----------------

    bool SideBySide => ModeSide.IsChecked == true;
    bool OneAtATime => ModeOne.IsChecked == true;
    bool Differences => ModeDiff.IsChecked == true;
    bool SliderMode => !SideBySide && !OneAtATime && !Differences;

    void OnMode(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var spot = Centre();
        _wantDifference = Differences;
        _vd = null;
        ApplyMode();
        ShowPictures();
        ApplyZoom(spot);
    }

    void ApplyMode()
    {
        Gap.Width = new GridLength(SideBySide ? 6 : 0);
        SecondColumn.Width = SideBySide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Scroller2.Visibility = SideBySide ? Visibility.Visible : Visibility.Collapsed;
        TopPicture.Visibility = SliderMode ? Visibility.Visible : Visibility.Collapsed;
        SidePicker.Visibility = OneAtATime ? Visibility.Visible : Visibility.Collapsed;
        UpdateHint();
        UpdateBadges();
    }

    void UpdateHint()
    {
        if (Playing && _po is not null && PairPlayback.Size(_po).W < _po.Width - 1)
        {
            Hint.Text = Differences
                ? "Playing at a reduced size, which hides some of the differences. Pause to see them all."
                : "Playing at a reduced size, without sound. Pause to see the exact frames in full detail.";
            return;
        }
        if (Differences)
        {
            Hint.Text = $"Black means identical; brighter means more changed. Differences are shown {PictureDifference.Gain} times stronger than they are.";
            return;
        }
        Hint.Text = (SliderMode ? "Drag the line: original on the left, compressed on the right."
            : SideBySide ? "Both pictures zoom and move together." : "X switches between the two.")
            + " Double-click zooms to actual size (100%) at that spot.";
    }

    void OnSide(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _showCopy = ShowCopy.IsChecked == true;
        UpdateBadges();
        ShowPictures();
    }

    void Toggle()
    {
        if (!OneAtATime) ModeOne.IsChecked = true;
        else if (_showCopy) ShowOriginal.IsChecked = true;
        else ShowCopy.IsChecked = true;
    }

    void UpdateBadges()
    {
        if (Differences)
        {
            BadgeText.Text = $"Differences, {PictureDifference.Gain}× stronger";
            RightBadgeText.Text = _difference is not { } d ? ""
                : d.Identical ? "No differences in this frame"
                : string.Format(CultureInfo.CurrentCulture, "{0} of color values differ · average {1:0.00}, biggest {2} of 255",
                    d.ChangedShare < 0.01 ? "Under 1%" : d.ChangedShare.ToString("0%", CultureInfo.CurrentCulture), d.Average, d.Biggest);
            RightBadge.Visibility = _difference is null ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        var copy = _copyLabel + _copySize + (_ssim is double s ? $" · SSIM {s.ToString("0.000", CultureInfo.CurrentCulture)}" : "");
        BadgeText.Text = OneAtATime && _showCopy ? copy : "Original" + _originalSize;
        RightBadgeText.Text = copy;
        RightBadge.Visibility = OneAtATime ? Visibility.Collapsed : Visibility.Visible;
    }

    void SetOpacity(double o) => Picture.Opacity = TopPicture.Opacity = Picture2.Opacity = o;

    void ShowPictures()
    {
        BitmapSource? original = _vo ?? _bo, copy = _vc ?? _bc;
        var was = FullSize(Picture);
        Picture.Source = Differences ? _vd ?? DifferencePicture(original, copy) : SideBySide || (OneAtATime && !_showCopy) ? original : copy;
        TopPicture.Source = SliderMode ? original : null;
        Picture2.Source = SideBySide ? copy : null;
        Divider.Visibility = SliderMode && _bo is not null && _bc is not null ? Visibility.Visible : Visibility.Collapsed;
        bool needO = !OneAtATime || !_showCopy, needC = !OneAtATime || _showCopy;
        if (_po is not null && _pc is not null)
            Status.Text = _bo is null && _bc is null ? "This moment couldn't be read."
                : needO && _bo is null ? "The original couldn't be read at this moment."
                : needC && _bc is null ? "The compressed copy couldn't be read at this moment." : "";
        if (FullSize(Picture) != was || was is null) ApplyZoom(null);
        PlaceDivider();
    }

    // ---------------- Differences ----------------

    PictureDifference? _difference; // the numbers for the frame shown
    WriteableBitmap? _vd;           // the moving differences
    byte[]? _movingDifference;      // filled off the UI thread, before each frame is shown
    volatile bool _wantDifference;  // Differences, readable from the playback thread
    int _differenceAge;

    /// <summary>The strengthened differences of two pictures, with the numbers in <see cref="_difference"/>. A copy of
    /// another size is scaled to the original's.</summary>
    BitmapSource? DifferencePicture(BitmapSource? original, BitmapSource? copy)
    {
        _difference = null;
        BitmapSource? picture = null;
        if (original is not null && copy is not null)
        {
            int w = original.PixelWidth, h = original.PixelHeight;
            if (copy.PixelWidth != w || copy.PixelHeight != h)
                copy = new TransformedBitmap(copy, new ScaleTransform(w / (double)copy.PixelWidth, h / (double)copy.PixelHeight));
            byte[] a = Pixels(original, w, h), b = Pixels(copy, w, h);
            _difference = PictureDifference.Compute(a, b, a);
            picture = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, a, w * 4);
            picture.Freeze();
        }
        UpdateBadges();
        return picture;
    }

    static byte[] Pixels(BitmapSource picture, int w, int h)
    {
        var bytes = new byte[w * 4 * h];
        new FormatConvertedBitmap(picture, PixelFormats.Bgr32, null, 0).CopyPixels(new Int32Rect(0, 0, w, h), bytes, w * 4, 0);
        return bytes;
    }

    /// <summary>On the playback thread: the differences of the pair about to be shown, when that view is open.</summary>
    PictureDifference? MovingDifference(byte[] pair)
    {
        if (!_wantDifference) return null;
        int half = pair.Length / 2;
        if (_movingDifference?.Length != half) _movingDifference = new byte[half];
        return PictureDifference.Compute(pair.AsSpan(0, half), pair.AsSpan(half), _movingDifference);
    }

    void ShowMovingDifference(PictureDifference? d, int w, int h)
    {
        if (!Differences || d is null) return;
        bool first = _vd is null;
        _vd ??= new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        _vd.WritePixels(new Int32Rect(0, 0, w, h), _movingDifference!, w * 4, 0);
        if (first) ShowPictures();
        if (first || ++_differenceAge >= 12) // numbers that change every frame can't be read
        {
            _differenceAge = 0;
            _difference = d;
            UpdateBadges();
        }
    }

    /// <summary>The size in pixels of the video an image shows: while playing, the exact frame's, not the reduced picture's,
    /// so the zoom doesn't jump.</summary>
    (int W, int H)? FullSize(Image image)
    {
        if (image.Source is not BitmapSource shown) return null;
        var still = shown == _vo || shown == _vd ? _bo : shown == _vc ? _bc : shown;
        return still is null ? (shown.PixelWidth, shown.PixelHeight) : (still.PixelWidth, still.PixelHeight);
    }

    // ---------------- The line ----------------

    double _split = 0.5; // share of the view's width, so the line stays put while the picture moves under it

    void OnDivider(object sender, DragDeltaEventArgs e)
    {
        if (Scroller.ViewportWidth <= 0) return;
        _split = Math.Clamp(_split + e.HorizontalChange / Scroller.ViewportWidth, 0, 1);
        PlaceDivider();
    }

    void OnViewSize(object sender, SizeChangedEventArgs e) => PlaceDivider();

    /// <summary>Puts the line at its share of the view and cuts the original off there.</summary>
    void PlaceDivider()
    {
        if (!SliderMode || TopPicture.Source is null || TopPicture.ActualWidth <= 0 || Scroller.ViewportWidth <= 0) return;
        double x = _split * Scroller.ViewportWidth;
        Divider.Margin = new Thickness(x - Divider.Width / 2, 0, -Divider.Width, 0);
        double cut = Scroller.TransformToVisual(TopPicture).Transform(new Point(x, 0)).X;
        TopPicture.Clip = new RectangleGeometry(new Rect(0, 0, Math.Clamp(cut, 0, TopPicture.ActualWidth), TopPicture.ActualHeight));
    }

    /// <summary>The two views of Side by side scroll together; the line's cut follows the scrolling.</summary>
    void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (SideBySide && sender is ScrollViewer from && (e.HorizontalChange != 0 || e.VerticalChange != 0))
        {
            var to = from == Scroller ? Scroller2 : Scroller;
            to.ScrollToHorizontalOffset(from.HorizontalOffset);
            to.ScrollToVerticalOffset(from.VerticalOffset);
        }
        PlaceDivider();
    }

    // ---------------- Zoom and moving around ----------------

    double Zoom => Zoom200.IsChecked == true ? 2 : Zoom100.IsChecked == true ? 1 : 0;

    void OnZoom(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) ApplyZoom(null);
    }

    /// <summary>The middle of the view as a share of the picture (0–1).</summary>
    Point Centre() => Scroller.ExtentWidth > 0 && Scroller.ExtentHeight > 0
        ? new Point((Scroller.HorizontalOffset + Scroller.ViewportWidth / 2) / Scroller.ExtentWidth,
                    (Scroller.VerticalOffset + Scroller.ViewportHeight / 2) / Scroller.ExtentHeight)
        : new Point(0.5, 0.5);

    /// <summary>Sizes the pictures for the zoom, keeping <paramref name="focus"/> (0–1 across the picture), or the
    /// centre of the view, in the middle.</summary>
    void ApplyZoom(Point? focus)
    {
        var f = focus ?? Centre();
        double z = Zoom;
        var dpi = VisualTreeHelper.GetDpi(this);
        bool zoomed = z > 0 && Picture.Source is not null;
        foreach (var image in new[] { Picture, TopPicture, Picture2 })
        {
            var size = FullSize(image);
            // 100% means one video pixel per screen pixel: WPF counts in 1/96 inch, so divide by the display scaling.
            image.Stretch = zoomed ? Stretch.Fill : Stretch.Uniform;
            image.Width = zoomed && size is not null ? size.Value.W * z / dpi.DpiScaleX : double.NaN;
            image.Height = zoomed && size is not null ? size.Value.H * z / dpi.DpiScaleY : double.NaN;
            // Zoomed, pixels as they are, not smoothed: the point is to see the copy's real detail.
            RenderOptions.SetBitmapScalingMode(image, zoomed && _vo is null ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        }
        foreach (var view in new[] { Scroller, Scroller2 })
        {
            view.HorizontalScrollBarVisibility = view.VerticalScrollBarVisibility = zoomed ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            view.Cursor = zoomed ? Cursors.SizeAll : null;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (zoomed)
            {
                Scroller.ScrollToHorizontalOffset(f.X * Scroller.ExtentWidth - Scroller.ViewportWidth / 2);
                Scroller.ScrollToVerticalOffset(f.Y * Scroller.ExtentHeight - Scroller.ViewportHeight / 2);
            }
            PlaceDivider();
        });
    }

    Point? _panFrom;
    double _panH, _panV;

    void OnPanStart(object sender, MouseButtonEventArgs e)
    {
        var view = (ScrollViewer)sender;
        var at = e.GetPosition(view);
        if (at.X >= view.ViewportWidth || at.Y >= view.ViewportHeight) return; // on a scroll bar
        if (e.ClickCount == 2 && Picture.Source is not null)
        {
            // Double-click: 100% at that spot, or back to the whole picture.
            if (Zoom == 0)
            {
                var image = view == Scroller2 ? Picture2 : Picture;
                var p = e.GetPosition(image);
                var focus = new Point(Math.Clamp(p.X / Math.Max(1, image.ActualWidth), 0, 1), Math.Clamp(p.Y / Math.Max(1, image.ActualHeight), 0, 1));
                Zoom100.IsChecked = true; // OnZoom keeps the centre; the clicked spot is applied next
                ApplyZoom(focus);
            }
            else ZoomFit.IsChecked = true;
            e.Handled = true;
            return;
        }
        if (Zoom == 0) return;
        _panFrom = at;
        _panH = view.HorizontalOffset;
        _panV = view.VerticalOffset;
        view.CaptureMouse();
        e.Handled = true;
    }

    void OnPanMove(object sender, MouseEventArgs e)
    {
        var view = (ScrollViewer)sender;
        if (_panFrom is not Point from || !view.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(view);
        view.ScrollToHorizontalOffset(_panH - (p.X - from.X));
        view.ScrollToVerticalOffset(_panV - (p.Y - from.Y));
    }

    void OnPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (_panFrom is null) return;
        _panFrom = null;
        ((ScrollViewer)sender).ReleaseMouseCapture();
    }

    // ---------------- Keys ----------------

    void OnKey(object sender, KeyEventArgs e)
    {
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        switch (e.Key)
        {
            case Key.Space: if (!e.IsRepeat) TogglePlay(); break;
            case Key.X: Toggle(); break;
            case Key.Left: if (shift) MoveTo(_t - 1, now: false); else StepFrame(-1); break;
            case Key.Right: if (shift) MoveTo(_t + 1, now: false); else StepFrame(1); break;
            case Key.S: ModeSlider.IsChecked = true; break;
            case Key.B: ModeSide.IsChecked = true; break;
            case Key.D: ModeDiff.IsChecked = true; break;
            case Key.F: ZoomFit.IsChecked = true; break;
            case Key.D1 or Key.NumPad1: Zoom100.IsChecked = true; break;
            case Key.D2 or Key.NumPad2: Zoom200.IsChecked = true; break;
            default: return;
        }
        e.Handled = true;
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();
}
