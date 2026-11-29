using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace LinkCloudPlayer.Views;

/// <summary>
/// The video player, shown inside MainWindow in place of the library.
/// Raises <see cref="CloseRequested"/> when the user hits Back.
/// </summary>
public partial class PlayerView : UserControl
{
    // VLC's decoder-level buffer ("pts delay") for network streams. Keep this
    // at VLC's default of 1s: measured on these files, anything above ~1.5s
    // makes the audio decoder lag the video on resume/seek, so VLC drops
    // and flushes audio (an audible cut right after un-pausing) and pausing
    // takes effect late. Read-ahead of the actual download is handled
    // separately, below the decoders, by StreamCacheProxy (up to 512 MB on
    // disk) - that's what keeps playback smooth and what the buffered bar
    // shows.
    private const int NetworkCachingMs = 1_000;

    // If VLC itself reports an error (rare with the proxy, which retries
    // network failures underneath it), the media is reopened at the last
    // position this many times before the error is shown.
    private const int MaxReconnects = 3;

    private readonly FileItem _file;
    private readonly long _startMs;
    private readonly string _title;
    private readonly WatchProgressStore _progressStore;
    private readonly LibVLC _libVlc; // shared (PlayerEngine) - not disposed here
    private readonly Func<string> _originUrl; // builds it with the current login token
    private StreamCacheProxy? _proxy;
    private readonly MediaPlayer _mediaPlayer;
    private Media _media;
    private bool _mediaUsesHw;         // _media was created with hardware decoding on
    private readonly DispatcherTimer _progressTimer;
    private long _lastTimeMs;          // last position reported by libvlc (written on its thread)
    private long _restartedAtMs;
    private int _reconnects;
    private PlayerControlsWindow? _controls;
    private Window? _host;
    private string? _pendingError;
    private bool _cleanedUp;
    private bool _ended;

    private bool _isFullscreen;
    private WINDOWPLACEMENT _restorePlacement;
    private WindowState _restoreState;
    private WindowStyle _restoreStyle;
    private ResizeMode _restoreResizeMode;


    public event Action? CloseRequested;

    /// <summary>
    /// Raised once the controls overlay (with its "Loading..." startup cover)
    /// has drawn its first frame. From then on the cover hides everything
    /// underneath, so whatever was shown while opening can be removed
    /// without a blank frame in between.
    /// </summary>
    public event Action? Ready;

    /// <param name="libVlc">The shared engine from <see cref="PlayerEngine"/>.</param>
    /// <param name="originUrl">Builds the server stream URL (used directly if there's no proxy).
    /// Built fresh each time, so a reconnect uses the current login token.</param>
    /// <param name="proxy">Local caching proxy, owned (and disposed) by this view from now on.</param>
    public PlayerView(FileItem file, string title, LibVLC libVlc, Func<string> originUrl, StreamCacheProxy? proxy,
        long startMs, WatchProgressStore progressStore)
    {
        InitializeComponent();
        _file = file;
        _startMs = startMs;
        _title = title;
        _progressStore = progressStore;
        _libVlc = libVlc;
        _originUrl = originUrl;
        _proxy = proxy;
        _lastTimeMs = startMs;
        _restartedAtMs = startMs;

        _mediaPlayer = new MediaPlayer(_libVlc)
        {
            // The overlay window handles all input; don't let the native
            // video surface swallow mouse/keyboard events.
            EnableMouseInput = false,
            EnableKeyInput = false,
        };
        _mediaPlayer.EncounteredError += OnEncounteredError;
        _mediaPlayer.EndReached += OnEndReached;
        _mediaPlayer.TimeChanged += OnTimeChanged;

        // Kept alive (not disposed right after Play) so its read statistics
        // can drive the buffered-range estimate when there's no proxy.
        // Played in OnLoaded, once the video surface's window exists.
        _media = CreateMedia(startMs, []);

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _progressTimer.Tick += (_, _) => SaveProgress();

        Loaded += OnLoaded;
        Unloaded += (_, _) => Cleanup();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_controls is not null || _cleanedUp) return;
        _host = Window.GetWindow(this)!;

        _controls = new PlayerControlsWindow(
            _mediaPlayer, _title, _file.SizeBytes, ReadBytes,
            _startMs, _proxy) { Owner = _host };
        _controls.FullscreenToggleRequested += ToggleFullscreen;
        _controls.ExitFullscreenRequested += () => { if (_isFullscreen) ToggleFullscreen(); };
        _controls.CloseRequested += () => CloseRequested?.Invoke();
        _controls.HardwareDecodingChanged += OnHardwareDecodingChanged;
        _controls.ContentRendered += (_, _) => RaiseReady();
        PositionControls(); // in place before it's first shown, not moved after
        _controls.Show();
        // Safety net: never leave the opening screen up if no render is reported.
        var readyFallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        readyFallback.Tick += (_, _) => { readyFallback.Stop(); RaiseReady(); };
        readyFallback.Start();

        _host.LocationChanged += OnHostMoved;
        _host.SizeChanged += OnHostMoved;
        _host.StateChanged += OnHostMoved;
        _host.Activated += OnHostActivated;
        _host.PreviewKeyDown += OnHostKeyDown;
        _host.Closing += OnHostClosing;
        Root.SizeChanged += OnHostMoved;
        Application.Current.Activated += OnAppActivationChanged;
        Application.Current.Deactivated += OnAppActivationChanged;

        PositionControls();
        _progressTimer.Start();
        if (_pendingError is not null) _controls.ShowError(_pendingError);

        // The surface's native window exists once this view is loaded. Set it
        // before Play, so libvlc never opens a video window of its own.
        _mediaPlayer.Hwnd = VideoSurface.Handle;
        PlayCurrentMedia();
    }

    // Plays _media, keeping the hardware-decoding crash guard armed for
    // exactly as long as a hardware-decoded media can be live: armed before
    // a hardware one starts, disarmed only after Play() has stopped (and torn
    // down) a hardware one being replaced by a software one.
    private void PlayCurrentMedia()
    {
        if (_mediaUsesHw)
        {
            HardwareDecodingGuard.Begin();
            _mediaPlayer.Play(_media);
        }
        else
        {
            _mediaPlayer.Play(_media);
            HardwareDecodingGuard.End();
        }
    }

    // The user flipped "Hardware decoding" in the player: save it and reopen
    // the video at the same spot with the new decoder.
    private void OnHardwareDecodingChanged(bool enabled)
    {
        if (_cleanedUp || AppSettings.Current.HardwareDecoding == enabled) return;
        AppSettings.Current.HardwareDecoding = enabled;
        AppSettings.Current.Save();
        AppLog.Write("stream.log", $"hardware decoding turned {(enabled ? "on" : "off")} by the user - reopening");
        Reconnect();
    }

    private void RaiseReady()
    {
        var ready = Ready;
        Ready = null; // once
        if (ready is null || _cleanedUp) return;
        // One more render pass so the overlay frame is really on screen
        // before the screen beneath it is swapped.
        Dispatcher.BeginInvoke(() => { if (!_cleanedUp) ready(); }, DispatcherPriority.Background);
    }

    private long? ReadBytes()
    {
        try { return _media.Statistics.ReadBytes; }
        catch { return null; }
    }

    // ───────────────────────── Overlay positioning ─────────────────────────

    private void OnHostMoved(object? sender, EventArgs e) => PositionControls();

    // The controls window is a separate top-level window overlaid on this
    // view - it has to be kept in sync with this view's screen position/size.
    private void PositionControls()
    {
        if (_controls is null || _host is null || _host.WindowState == WindowState.Minimized || !Root.IsLoaded) return;
        if (PresentationSource.FromVisual(Root) is null) return;
        var topLeft = Root.PointToScreen(new Point(0, 0));
        var dpi = VisualTreeHelper.GetDpi(this);
        _controls.Left = topLeft.X / dpi.DpiScaleX;
        _controls.Top = topLeft.Y / dpi.DpiScaleY;
        _controls.Width = Root.ActualWidth;
        _controls.Height = Root.ActualHeight;
    }

    // ───────────────────────── Keyboard ─────────────────────────

    private void OnHostKeyDown(object sender, KeyEventArgs e)
    {
        if (_controls is not null && _controls.HandleKey(e.Key)) e.Handled = true;
    }

    // ───────────────────────── Errors / end ─────────────────────────

    // Media for the current stream source (the proxy, or the server directly
    // if there's none), starting at startMs. External subtitle files the
    // user had loaded are re-attached.
    private Media CreateMedia(long startMs, IReadOnlyList<string> externalSubtitles)
    {
        var media = new Media(_libVlc, _proxy?.Url ?? _originUrl(), FromType.FromLocation);
        // Decoder per the user's setting. This per-media option overrides the
        // engine's global --avcodec-hw=none (verified: d3d11va then decodes to
        // d3d11va_vld surfaces on the GPU; none decodes to yuv420p on the CPU).
        // If the GPU can't decode a particular format, libvlc falls back to the CPU by itself.
        _mediaUsesHw = AppSettings.Current.HardwareDecoding;
        media.AddOption(_mediaUsesHw ? ":avcodec-hw=d3d11va" : ":avcodec-hw=none");
        media.AddOption($":network-caching={NetworkCachingMs}");
        if (startMs > 0)
            media.AddOption(":start-time=" + (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
        foreach (var uri in externalSubtitles)
            media.AddSlave(MediaSlaveType.Subtitle, 4, uri);
        return media;
    }

    // libvlc thread.
    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        if (e.Time <= 0) return;
        Interlocked.Exchange(ref _lastTimeMs, e.Time);
        // Playing fine for a while since the last reconnect: reset the budget.
        if (e.Time > Interlocked.Read(ref _restartedAtMs) + 15_000) Interlocked.Exchange(ref _reconnects, 0);
    }

    private void OnEncounteredError(object? sender, EventArgs e) => Dispatcher.BeginInvoke(async () =>
    {
        if (_cleanedUp) return;
        if (_reconnects < MaxReconnects)
        {
            var attempt = Interlocked.Increment(ref _reconnects);
            AppLog.Write("stream.log", $"player error, reconnecting (attempt {attempt}/{MaxReconnects})");
            _controls?.ShowReconnecting();
            await Task.Delay(TimeSpan.FromSeconds(attempt));
            if (!_cleanedUp) Reconnect();
            return;
        }

        const string message = "Can't play this file. The codec may not be supported, or the server is unreachable.";
        if (_controls is null) _pendingError = message;
        else _controls.ShowError(message);
    });

    // Reopens the stream at the last known position, keeping the user's
    // audio/subtitle choices. If the proxy has given up (e.g. the server
    // refused it), switches to streaming the server URL directly.
    private void Reconnect()
    {
        if (_proxy is { IsFailed: true })
        {
            AppLog.Write("stream.log", "stream cache failed, switching to direct streaming");
            _proxy.Dispose();
            _proxy = null;
            _controls?.SetProxy(null);
        }

        var resumeAt = Interlocked.Read(ref _lastTimeMs);
        Interlocked.Exchange(ref _restartedAtMs, resumeAt);
        var subtitles = _controls?.ExternalSubtitles ?? [];
        _controls?.OnPlaybackRestarting(resumeAt);

        var old = _media;
        _media = CreateMedia(resumeAt, subtitles);
        PlayCurrentMedia();
        old.Dispose();
    }

    private void OnEndReached(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _ended = true;
        _progressStore.Remove(_file.Id);
    });

    // ───────────────────────── Watch progress ─────────────────────────

    private void SaveProgress()
    {
        if (_ended) return;
        var length = _mediaPlayer.Length;
        var time = _mediaPlayer.Time;
        if (length <= 0 || time <= 0) return;
        // Under 30s isn't worth a Continue Watching entry - and must not
        // overwrite an older resume point after "Play from beginning".
        if (time < 30_000) return;
        _progressStore.Update(_file.Id, time, length);
    }

    // ───────────────────────── Fullscreen ─────────────────────────
    // Fullscreen = borderless window sized to exactly cover its monitor
    // (WindowStyle=None + Maximized is unreliable in WPF: the window
    // overhangs the screen edges and the taskbar can stay on top).
    //
    // Smoothness: changing WPF's WindowState/WindowStyle/Left/Top/Width/
    // Height one by one makes the window visibly step through every
    // intermediate state (plus the Windows minimize/maximize animation and
    // the overlay lagging behind), which looks like stuttering. Instead:
    //  - the Windows window animation is switched off for the transition,
    //  - the overlay is hidden until it has been re-positioned,
    //  - the geometry change is ONE Win32 call (SetWindowPos for the monitor
    //    rect, SetWindowPlacement to go back - straight to maximized if the
    //    window was maximized before).

    private void ToggleFullscreen()
    {
        if (_host is null) return;
        var hwnd = new WindowInteropHelper(_host).Handle;
        if (hwnd == IntPtr.Zero) return;

        SetTransitionsDisabled(hwnd, true);
        if (_controls is not null) _controls.Opacity = 0;

        if (!_isFullscreen) EnterFullscreen(hwnd);
        else ExitFullscreen(hwnd);

        UpdateTopmost();
        _controls?.SetFullscreenState(_isFullscreen);
        _host.Activate();

        // Once layout has caught up with the new size: put the overlay back
        // exactly over the video, show it, and give the window its normal
        // animations back.
        Dispatcher.BeginInvoke(() =>
        {
            PositionControls();
            if (_controls is not null) _controls.Opacity = 1;
            SetTransitionsDisabled(hwnd, false);
        }, DispatcherPriority.Loaded);
    }

    private void EnterFullscreen(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;
        var m = info.rcMonitor;

        _restoreState = _host!.WindowState;
        _restoreStyle = _host.WindowStyle;
        _restoreResizeMode = _host.ResizeMode;
        _restorePlacement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        GetWindowPlacement(hwnd, ref _restorePlacement); // normal bounds, even while maximized

        _host.ResizeMode = ResizeMode.NoResize;
        _host.WindowStyle = WindowStyle.None;

        if (_restoreState == WindowState.Maximized)
        {
            // Un-maximize straight onto the monitor rect (instead of first
            // shrinking back to the old normal size). Placement uses
            // work-area-relative coordinates.
            var dx = info.rcWork.Left - m.Left;
            var dy = info.rcWork.Top - m.Top;
            var p = _restorePlacement;
            p.flags = 0;
            p.showCmd = SW_SHOWNORMAL;
            p.rcNormalPosition = new RECT { Left = m.Left - dx, Top = m.Top - dy, Right = m.Right - dx, Bottom = m.Bottom - dy };
            SetWindowPlacement(hwnd, ref p);
        }

        // Exact screen coordinates, one call.
        SetWindowPos(hwnd, IntPtr.Zero, m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top,
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        _isFullscreen = true;
    }

    private void ExitFullscreen(IntPtr hwnd)
    {
        _isFullscreen = false;
        _host!.WindowStyle = _restoreStyle;
        _host.ResizeMode = _restoreResizeMode;

        // One step back to exactly where the window was - maximized or not.
        var p = _restorePlacement;
        p.flags = 0;
        if (_restoreState == WindowState.Maximized)
        {
            // Maximize directly from the fullscreen rect (SetWindowPlacement
            // alone would first jump to the old normal size, then maximize),
            // then - already maximized, so nothing moves - put back the
            // remembered normal bounds for a later un-maximize.
            ShowWindow(hwnd, SW_MAXIMIZE);
            p.showCmd = SW_SHOWMAXIMIZED;
        }
        else
        {
            p.showCmd = SW_SHOWNORMAL;
        }
        SetWindowPlacement(hwnd, ref p);
    }

    private static void SetTransitionsDisabled(IntPtr hwnd, bool disabled)
    {
        try
        {
            var value = disabled ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref value, sizeof(int));
        }
        catch { /* cosmetic only */ }
    }

    // Stay above the taskbar while fullscreen, but only while this app is in
    // the foreground - otherwise alt-tabbed apps would be stuck behind us.
    private void OnAppActivationChanged(object? sender, EventArgs e) => UpdateTopmost();
    private void OnHostActivated(object? sender, EventArgs e) => UpdateTopmost();

    private void UpdateTopmost()
    {
        if (_host is null) return;
        var appActive = Application.Current.Windows.OfType<Window>().Any(w => w.IsActive);
        var topmost = _isFullscreen && appActive;
        if (_host.Topmost != topmost) _host.Topmost = topmost;
        if (_controls is not null && _controls.Topmost != topmost) _controls.Topmost = topmost;
    }

    // ───────────────────────── Teardown ─────────────────────────

    private void OnHostClosing(object? sender, System.ComponentModel.CancelEventArgs e) => Cleanup();

    /// <summary>Stops playback, saves progress and releases the player. Safe to call twice.</summary>
    public void Shutdown() => Cleanup();

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        SaveProgress();
        _progressTimer.Stop();
        if (_isFullscreen) ToggleFullscreen();

        if (_host is not null)
        {
            _host.LocationChanged -= OnHostMoved;
            _host.SizeChanged -= OnHostMoved;
            _host.StateChanged -= OnHostMoved;
            _host.Activated -= OnHostActivated;
            _host.PreviewKeyDown -= OnHostKeyDown;
            _host.Closing -= OnHostClosing;
            _host.Topmost = false;
        }
        Root.SizeChanged -= OnHostMoved;
        Application.Current.Activated -= OnAppActivationChanged;
        Application.Current.Deactivated -= OnAppActivationChanged;

        _controls?.Close(); // unsubscribes its own MediaPlayer event handlers first
        _controls = null;
        _mediaPlayer.EncounteredError -= OnEncounteredError;
        _mediaPlayer.EndReached -= OnEndReached;
        _mediaPlayer.TimeChanged -= OnTimeChanged;
        _mediaPlayer.Stop();
        _mediaPlayer.Hwnd = IntPtr.Zero;
        _mediaPlayer.Dispose();
        VideoSurface.Dispose();
        _media.Dispose();
        // Everything that touched the GPU decoder is gone: this playback ended normally.
        HardwareDecodingGuard.End();
        // Stopped first, so VLC isn't mid-read when the local server goes away.
        _proxy?.Dispose();
        _proxy = null;
    }

    // ───────────────────────── Win32 ─────────────────────────

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMAXIMIZED = 3;
    private const int SW_MAXIMIZE = 3;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
