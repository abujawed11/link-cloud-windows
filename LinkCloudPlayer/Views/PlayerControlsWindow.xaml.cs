using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using Microsoft.Win32;

namespace LinkCloudPlayer.Views;

// A separate, borderless window overlaid on top of PlayerView's video
// surface, spanning its ENTIRE area (not just a bottom bar). Necessary
// because the video is rendered into a native child window (VideoSurface, an HwndHost), and
// a child HWND both paints over AND captures mouse input
// ahead of ordinary WPF siblings in the same window ("airspace") - any WPF
// control placed directly in PlayerView would be invisible and
// unclickable. PlayerView keeps this window positioned over its
// area.
//
// Because this is a layered window (AllowsTransparency), Windows lets clicks
// on fully transparent pixels fall through to the window underneath. Every
// region that needs mouse input is painted with an almost-invisible
// #01000000 brush in XAML for that reason - do not change those to
// Transparent.
public partial class PlayerControlsWindow : Window
{
    private static readonly float[] Rates = [0.5f, 0.75f, 1f, 1.25f, 1.5f, 2f];
    private static readonly TimeSpan HideDelay = TimeSpan.FromSeconds(3);
    private const double VolumeTrackWidth = 78; // VolumeArea expanded width (90) minus its 6px side margins
    private const double VolumeAreaWidth = 90;

    private readonly MediaPlayer _mediaPlayer;
    private readonly DispatcherTimer _hideTimer;
    private readonly DispatcherTimer _bufferTimer;

    // Buffered-range estimate (see UpdateBuffered) - used only without a proxy
    private readonly long _totalBytes;
    private readonly Func<long?> _readBytes;
    private long _bufferBaseBytes;
    private long _bufferBaseMs;
    private double _bufferedFraction;

    // Stream cache (exact buffered ranges, network stall detection)
    private StreamCacheProxy? _proxy;
    private readonly StoryboardPreview? _preview; // seek-bar preview frames (owned by PlayerView)
    private double _hoverFraction;
    private List<(double Start, double End)> _cachedRanges = [];
    private readonly List<Border> _rangeBars = [];

    // Cached ranges are in bytes, the seek bar is in time, and videos don't
    // have an even bitrate: dividing by the file size draws the ranges
    // minutes away from the playhead. So the bar maps bytes to time through
    // known (byte, time) pairs, both as 0-1 fractions, sorted by byte. After
    // each seek, VLC's new request starts at the byte where the seek target
    // is, so (that byte, seek time) is an exact pair (see TryAddTimeAnchor).
    // In between, bytes are spread evenly over time.
    private readonly List<(double Byte, double Time)> _timeAnchors = [];
    private long? _anchorSeekMs;   // seek waiting for its request to show up
    private int _anchorRequestId;  // proxy request id when that seek was made
    private long? _anchorKeyframeMs; // earliest time VLC reported since that seek's request opened
    private long _anchorOldMs;       // playback time just before the seek
    // VLC restarts decoding at the keyframe before the seek target; no
    // sensible encode puts keyframes further apart than this.
    private const long MaxKeyframeGapMs = 15_000;
    private long _lastDownloaded;
    private DateTime _lastSpeedSample = DateTime.UtcNow;
    private double _speedBps;
    private DateTime _lastTimeAdvance = DateTime.UtcNow;
    private long _lastSeenTime = -1;
    private readonly long _startMs;    // where playback was opened (resume point; 0 = beginning)
    private bool _netIndicatorShown;

    // Network stall hold (see UpdateBuffered). While VLC is starved of data
    // its clock keeps running, so when data returns every frame is "late"
    // and its decoder drops reference frames to catch up - a couple of
    // seconds of smeared, over-bright garbage until the next keyframe. So a
    // real stall pauses playback, and once data flows again it seeks back to
    // where the picture froze: a seek restarts decoding cleanly from a keyframe.
    private static readonly TimeSpan StallResumeCushion = TimeSpan.FromSeconds(2);
    private bool _stallHold;            // paused by us because of a stall (not by the user)
    private long? _resyncAtMs;          // seek here before playing on after a stall
    private DateTime? _dataFlowingSince;

    // User's track choices, re-applied if the stream is reopened (PlayerView.Reconnect)
    private int? _chosenAudio;
    private int? _chosenSpu;              // an embedded track, or -1 = Off
    private ExternalSub? _chosenExternal; // or one of the external subtitle files
    private bool _reapplyTracks;
    private bool _tracksStarted;          // first-play track setup has run

    // External subtitle files: the ones saved on the server for this video
    // (see SubtitleSync) plus any loaded here. They are attached to the
    // running player one at a time, so each one's track id is known, and
    // again after a reconnect (a new Media has none).
    private sealed class ExternalSub
    {
        public required string Label;
        public required string Uri;
        public SavedSubtitle? Saved;   // null until it's on the server
        public int? TrackId;           // its SPU track once attached
        public bool Attached;
        public bool Removed;           // hidden from the menu (libvlc can't detach a track)
    }
    private readonly SubtitleSync? _subtitleSync;
    private readonly Task<List<SubtitleSync.Local>> _savedSubtitles;
    private bool _savedSubtitlesMerged;
    private readonly List<ExternalSub> _externalSubs = [];
    private readonly SemaphoreSlim _attachLock = new(1, 1);
    private int _tracksGen;               // bumped on reconnect: stale track work stops
    private int? _serverSelectedId;       // the server's selected subtitle, as last known
    private DispatcherTimer? _noticeTimer;

    // Seek state
    private bool _scrubbing;
    private double _scrubFraction;
    private long? _pendingSeekMs;      // target of the last seek, until playback catches up
    private DateTime _pendingSeekAt;
    private double _displayFraction;   // what the seek bar currently shows
    private bool _showRemaining;

    // Volume state
    private bool _volumeDragging;
    // Restored from the last session; saved back when the player closes.
    private int _volume = Math.Clamp(AppSettings.Current.PlayerVolume, 0, 100);
    // Tracked here rather than read from libvlc: MediaPlayer.Mute is unreliable
    // until the audio output exists, and it is re-applied on every Playing.
    private bool _muted = AppSettings.Current.PlayerMuted;

    // Set when this window closes. PlayerView disposes the native player right
    // after that, but WPF can still deliver events here afterwards (MouseLeave
    // when the window disappears, lost mouse capture, libvlc callbacks already
    // queued on the dispatcher). Touching the disposed player from any of
    // them is a native access violation that kills the app, so every entry
    // point that uses _mediaPlayer checks this first.
    private bool _closed;

    // False until the first frame is actually playing; until then the
    // StartupCover hides the video area and the bottom bar is invisible.
    private bool _revealed;

    // UI state
    private bool _chromeVisible = true;
    private bool _isFullscreen;
    private bool _isMini;              // shown as the mini player over the library
    private Point _lastMousePos;
    private float _rate = 1f;

    public event Action? FullscreenToggleRequested;
    public event Action? ExitFullscreenRequested;
    public event Action? CloseRequested;
    public event Action? MinimizeRequested; // switch to the mini player
    public event Action? ExpandRequested;   // back from the mini player to full size

    /// <param name="totalBytes">File size, for the buffered-range estimate (0 = unknown).</param>
    /// <param name="readBytes">Bytes the player has read from the stream so far.</param>
    /// <param name="startMs">Where playback starts (resume position).</param>
    /// <param name="proxy">The local stream cache, if playback goes through one.</param>
    /// <param name="preview">Seek-bar preview frames, if the server makes storyboards.</param>
    public PlayerControlsWindow(MediaPlayer mediaPlayer, string title, long totalBytes, Func<long?> readBytes, long startMs,
        StreamCacheProxy? proxy, StoryboardPreview? preview = null, SubtitleSync? subtitles = null)
    {
        InitializeComponent();
        _subtitleSync = subtitles;
        // Fetched while the stream opens; attached once it plays.
        _savedSubtitles = subtitles is null ? Task.FromResult(new List<SubtitleSync.Local>()) : LoadSavedSubtitlesAsync(subtitles);
        _mediaPlayer = mediaPlayer;
        TitleText.Text = title;
        MiniTitleText.Text = title;
        _totalBytes = totalBytes;
        _readBytes = readBytes;
        _bufferBaseMs = startMs;
        _startMs = startMs;
        _proxy = proxy;
        _preview = preview;
        if (_preview is not null) _preview.Updated += OnPreviewUpdated;
        if (startMs > 0) ExpectTimeAnchor(startMs); // resuming: the first real read is at startMs

        _bufferTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _bufferTimer.Tick += (_, _) => UpdateBuffered();

        _hideTimer = new DispatcherTimer { Interval = HideDelay };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (CanAutoHide()) HideChrome();
        };

        _mediaPlayer.TimeChanged += OnTimeChanged;
        _mediaPlayer.LengthChanged += OnLengthChanged;
        _mediaPlayer.Playing += OnPlaying;
        _mediaPlayer.Paused += OnPaused;
        _mediaPlayer.Stopped += OnStopped;
        _mediaPlayer.EndReached += OnEndReached;
        _mediaPlayer.Buffering += OnBuffering;

        SeekArea.SizeChanged += (_, _) => RenderSeekBar(_displayFraction);
        MiniProgress.SizeChanged += (_, _) => RenderSeekBar(_displayFraction);
        PreviewKeyDown += (_, e) => { if (HandleKey(e.Key)) e.Handled = true; };

        Loaded += (_, _) =>
        {
            ApplyVolume(); // not SetVolume: that would clear a restored mute
            RenderVolume();
            BottomBar.Opacity = 0;
            SetBuffering(true, "Loading...");
            _hideTimer.Start();
            _bufferTimer.Start();
        };
        Closing += (_, _) => { _closed = true; SaveVolume(); };
        Closed += (_, _) => { _closed = true; UnsubscribeAll(); };
    }

    private void UnsubscribeAll()
    {
        if (_preview is not null) _preview.Updated -= OnPreviewUpdated;
        // Unsubscribed before PlayerView.Cleanup() calls Stop()/Dispose() on
        // the same _mediaPlayer - a native callback landing mid-teardown and
        // trying to marshal onto a UI thread that is itself blocked inside
        // that teardown call is exactly how this used to hang on close.
        _hideTimer.Stop();
        _bufferTimer.Stop();
        _noticeTimer?.Stop();
        _mediaPlayer.TimeChanged -= OnTimeChanged;
        _mediaPlayer.LengthChanged -= OnLengthChanged;
        _mediaPlayer.Playing -= OnPlaying;
        _mediaPlayer.Paused -= OnPaused;
        _mediaPlayer.Stopped -= OnStopped;
        _mediaPlayer.EndReached -= OnEndReached;
        _mediaPlayer.Buffering -= OnBuffering;
    }

    // ───────────────────────── Public API (used by PlayerView) ─────────────────────────

    public void SetFullscreenState(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        FullscreenIcon.Data = (Geometry)FindResource(isFullscreen ? "IconFullscreenExit" : "IconFullscreen");
        BarTitleText.Text = isFullscreen ? TitleText.Text : "";
    }

    /// <summary>
    /// Switches between the full player and the compact mini-player controls.
    /// PlayerView resizes this window to match.
    /// </summary>
    public void SetMiniState(bool mini)
    {
        if (_closed || _isMini == mini) return;
        if (mini) ClosePanels();
        OnSeekMouseLeave(this, null);

        // Hand the shown/hidden state over to the other set of controls.
        var old = ActiveChrome;
        old.BeginAnimation(OpacityProperty, null);
        old.Visibility = Visibility.Collapsed;
        _isMini = mini;
        var now = ActiveChrome;
        now.BeginAnimation(OpacityProperty, null);
        now.Opacity = _chromeVisible ? 1 : 0;
        now.IsHitTestVisible = _chromeVisible;
        now.Visibility = Visibility.Visible;
        MiniFrame.Visibility = MiniProgress.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        RenderSeekBar(_displayFraction);
        // Mini: controls show on hover only (the box has just moved out from
        // under the mouse, so start hidden). Full size: show them as usual.
        if (mini) HideChrome();
        else ShowChrome();
    }

    public void ShowError(string message)
    {
        Reveal();
        SetBuffering(false);
        _noticeTimer?.Stop();
        ErrorText.Tag = null; // a real error, not a notice
        ErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        ShowChrome();
    }

    /// <summary>Shown while PlayerView reopens the stream after a playback error.</summary>
    public void ShowReconnecting()
    {
        if (_closed) return;
        ErrorText.Visibility = Visibility.Collapsed;
        SetBuffering(true, "Reconnecting...");
    }

    /// <summary>Called right before PlayerView reopens the stream at <paramref name="ms"/>.</summary>
    public void OnPlaybackRestarting(long ms)
    {
        if (_closed) return;
        ErrorText.Visibility = Visibility.Collapsed;
        _pendingSeekMs = ms;
        _pendingSeekAt = DateTime.UtcNow.AddSeconds(10); // hold the bar while it reconnects
        _bufferBaseMs = ms;
        _bufferBaseBytes = 0; // new Media, fresh statistics
        _bufferedFraction = 0;
        _reapplyTracks = true;
        _tracksGen++; // the old Media's track work is stale
        foreach (var sub in _externalSubs) { sub.Attached = false; sub.TrackId = null; }
        _stallHold = false;
        _resyncAtMs = null;
        ExpectTimeAnchor(ms);
    }

    /// <summary>PlayerView fell back from the stream cache to direct streaming.</summary>
    public void SetProxy(StreamCacheProxy? proxy)
    {
        _proxy = proxy;
        _cachedRanges = [];
        _timeAnchors.Clear();
        _anchorSeekMs = null;
        _netIndicatorShown = false;
        RenderSeekBar(_displayFraction);
    }

    /// <summary>Handles a player keyboard shortcut. Returns true if the key was used.</summary>
    public bool HandleKey(Key key)
    {
        if (_closed) return false;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (key)
        {
            case Key.Space:
            case Key.K:
            case Key.MediaPlayPause:
                TogglePlayPause(flash: true);
                return true;
            case Key.Left:
            case Key.J:
                Skip(-10_000);
                return true;
            case Key.Right:
            case Key.L:
                Skip(10_000);
                return true;
            case Key.Up:
                SetVolume(_volume + 5, showFlash: true);
                return true;
            case Key.Down:
                SetVolume(_volume - 5, showFlash: true);
                return true;
            case Key.M:
                ToggleMute();
                return true;
            case Key.I:
                (_isMini ? ExpandRequested : MinimizeRequested)?.Invoke();
                return true;
            case Key.F:
                if (_isMini) ExpandRequested?.Invoke();
                else FullscreenToggleRequested?.Invoke();
                return true;
            case Key.Home:
                SeekTo(0);
                return true;
            case Key.OemPeriod when shift:
                StepRate(+1);
                return true;
            case Key.OemComma when shift:
                StepRate(-1);
                return true;
            case >= Key.D0 and <= Key.D9:
                SeekToFraction((key - Key.D0) / 10.0);
                return true;
            case >= Key.NumPad0 and <= Key.NumPad9:
                SeekToFraction((key - Key.NumPad0) / 10.0);
                return true;
            case Key.Back:
                if (_isMini) return false;
                CloseRequested?.Invoke();
                return true;
            case Key.Escape:
                if (ClosePanels()) return true;
                if (_isFullscreen) { ExitFullscreenRequested?.Invoke(); return true; }
                return false;
        }
        return false;
    }

    // ───────────────────────── Playback ─────────────────────────

    private void TogglePlayPause(bool flash)
    {
        if (_closed) return;
        var state = _mediaPlayer.State;
        if (state == VLCState.Ended || state == VLCState.Stopped)
        {
            // libvlc won't resume from Ended; restart from the beginning.
            _mediaPlayer.Stop();
            _mediaPlayer.Play();
            if (flash) Flash("IconPlay");
            return;
        }

        if (_stallHold)
        {
            // Pressed while held for the network: becomes an ordinary pause
            // by the user (no auto-resume). Already paused, or about to be.
            _stallHold = false;
            _mediaPlayer.SetPause(true);
            PlayPauseIcon.Data = (Geometry)FindResource("IconPlay");
            if (flash) Flash("IconPause");
            ShowChrome();
            return;
        }

        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
            PlayPauseIcon.Data = (Geometry)FindResource("IconPlay");
            if (flash) Flash("IconPause");
            ShowChrome();
        }
        else
        {
            if (_resyncAtMs is long resync)
            {
                _resyncAtMs = null;
                SeekTo(resync);
            }
            _mediaPlayer.SetPause(false);
            PlayPauseIcon.Data = (Geometry)FindResource("IconPause");
            if (flash) Flash("IconPlay");
            RestartHideTimer();
        }
    }

    private long CurrentTimeMs => _pendingSeekMs ?? _mediaPlayer.Time;

    private void Skip(long deltaMs)
    {
        if (_closed) return;
        if (_mediaPlayer.Length <= 0) return;
        _resyncAtMs = null; // the user's seek restarts decoding anyway
        SeekTo(CurrentTimeMs + deltaMs);
        Flash(null, deltaMs > 0 ? "+10s" : "−10s");
        ShowChrome();
    }

    private void SeekToFraction(double fraction)
    {
        if (_closed) return;
        if (_mediaPlayer.Length <= 0) return;
        _resyncAtMs = null; // the user's seek restarts decoding anyway
        SeekTo((long)(fraction * _mediaPlayer.Length));
        ShowChrome();
    }

    private void SeekTo(long ms)
    {
        if (_closed) return;
        var length = _mediaPlayer.Length;
        if (length <= 0) return;
        ms = Math.Clamp(ms, 0, Math.Max(length - 500, 0));
        _pendingSeekMs = ms;
        _pendingSeekAt = DateTime.UtcNow;
        // Restart the buffered estimate from the new position.
        _bufferBaseMs = ms;
        _bufferBaseBytes = _readBytes() ?? 0;
        _bufferedFraction = 0;
        ExpectTimeAnchor(ms);
        _mediaPlayer.Time = ms;
        UpdateProgress(ms, length);
    }

    private void StepRate(int direction)
    {
        var index = Array.IndexOf(Rates, _rate);
        if (index < 0) index = Array.IndexOf(Rates, 1f);
        index = Math.Clamp(index + direction, 0, Rates.Length - 1);
        SetRate(Rates[index]);
        Flash(null, $"{_rate}x");
    }

    private void SetRate(float rate)
    {
        if (_closed) return;
        _rate = rate;
        _mediaPlayer.SetRate(rate);
    }

    // ───────────────────────── libvlc events (raised on libvlc threads) ─────────────────────────

    // Marshals a libvlc event onto the UI thread, dropping it if this window
    // has closed in the meantime (see _closed).
    private void OnUi(Action action) => Dispatcher.BeginInvoke(() =>
    {
        if (!_closed) action();
    });

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e) => OnUi(() =>
    {
        NoteKeyframeTime(e.Time);
        if (e.Time != _lastSeenTime)
        {
            _lastSeenTime = e.Time;
            _lastTimeAdvance = DateTime.UtcNow;
        }
        if (!_revealed)
        {
            UpdateProgress(e.Time, _mediaPlayer.Length); // bar already at the resume point when it fades in
            Reveal();
        }
        if (_scrubbing) return;
        if (_pendingSeekMs is long target)
        {
            // Hold the bar at the seek target until playback actually gets
            // there, so it doesn't jump back to the old position briefly.
            var caughtUp = Math.Abs(e.Time - target) < 2000;
            var timedOut = DateTime.UtcNow - _pendingSeekAt > TimeSpan.FromSeconds(4);
            if (!caughtUp && !timedOut) return;
            _pendingSeekMs = null;
        }
        UpdateProgress(e.Time, _mediaPlayer.Length);
    });

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e) =>
        OnUi(() => UpdateProgress(CurrentTimeMs, e.Length));

    private void OnPlaying(object? sender, EventArgs e) => OnUi(() =>
    {
        PlayPauseIcon.Data = (Geometry)FindResource("IconPause");
        SetBuffering(false);
        RestartHideTimer();
        if (_reapplyTracks || !_tracksStarted)
        {
            var reopened = _reapplyTracks;
            _reapplyTracks = false;
            _tracksStarted = true;
            _ = ApplyTracksWhenReadyAsync(reopened);
        }
        ApplyVolume(); // libvlc can drop volume/mute set before audio started
        // Safety net in case no TimeChanged arrives (unusual streams).
        if (!_revealed)
        {
            var fallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            fallback.Tick += (_, _) => { fallback.Stop(); if (!_closed) Reveal(); };
            fallback.Start();
        }
    });

    // Once the stream's tracks are known: attach the external subtitle files
    // (the saved ones on first play, all of them again after a reconnect),
    // then turn on the subtitle chosen here or saved as selected. After a
    // reconnect, also put back the audio track and speed the user had picked.
    private async Task ApplyTracksWhenReadyAsync(bool reopened)
    {
        var gen = _tracksGen;
        bool Stale() => _closed || gen != _tracksGen;
        try
        {
            var started = DateTime.UtcNow;
            while (_mediaPlayer.AudioTrackCount == 0 && _mediaPlayer.SpuCount == 0
                   && DateTime.UtcNow - started < TimeSpan.FromSeconds(6))
            {
                await Task.Delay(300);
                if (Stale()) return;
            }
            if (Stale()) return;
            if (reopened)
            {
                if (_chosenAudio is int audio) _mediaPlayer.SetAudioTrack(audio);
                if (Math.Abs(_rate - 1f) > 0.001f) _mediaPlayer.SetRate(_rate);
            }

            if (!_savedSubtitlesMerged)
            {
                var saved = await _savedSubtitles; // never throws (see LoadSavedSubtitlesAsync)
                if (_closed) return;
                if (!_savedSubtitlesMerged)
                {
                    _savedSubtitlesMerged = true;
                    foreach (var local in saved)
                    {
                        var sub = new ExternalSub { Label = local.Subtitle.Label, Uri = new Uri(local.Path).AbsoluteUri, Saved = local.Subtitle };
                        _externalSubs.Add(sub);
                        if (!local.Subtitle.Selected) continue;
                        _serverSelectedId = local.Subtitle.Id;
                        // Unless a subtitle was already picked here while this loaded.
                        if (_chosenSpu is null && _chosenExternal is null) _chosenExternal = sub;
                    }
                }
                if (Stale()) return;
            }

            var spuBefore = _mediaPlayer.Spu;
            if (!await AttachSubtitlesAsync(gen)) return;
            if (_chosenExternal is { TrackId: int track, Removed: false }) _mediaPlayer.SetSpu(track);
            else if (_chosenSpu is int spu) _mediaPlayer.SetSpu(spu);
            else if (_mediaPlayer.Spu != spuBefore) _mediaPlayer.SetSpu(spuBefore); // attaching changed nothing the user chose
            if (TracksPanel.Visibility == Visibility.Visible) BuildTracksPanel();
        }
        catch (Exception ex)
        {
            AppLog.Write("subtitles.log", $"track setup failed: {ex.Message}");
        }
    }

    private static async Task<List<SubtitleSync.Local>> LoadSavedSubtitlesAsync(SubtitleSync sync)
    {
        try
        {
            return await sync.LoadAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("subtitles.log", $"could not load saved subtitles: {ex.Message}");
            return [];
        }
    }

    // Attaches every external subtitle not attached yet, one at a time: the
    // track that appears after each AddSlave is that file's. Returns false if
    // the work went stale (window closed, or the stream was reopened).
    private async Task<bool> AttachSubtitlesAsync(int gen)
    {
        await _attachLock.WaitAsync();
        try
        {
            foreach (var sub in _externalSubs.ToList())
            {
                if (_closed || gen != _tracksGen) return false;
                if (sub.Attached || sub.Removed) continue;
                var before = SpuTrackIds();
                _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, sub.Uri, false);
                sub.Attached = true;
                var started = DateTime.UtcNow;
                while (DateTime.UtcNow - started < TimeSpan.FromSeconds(3))
                {
                    await Task.Delay(100);
                    if (_closed || gen != _tracksGen) return false;
                    var added = SpuTrackIds().Except(before).ToList();
                    if (added.Count == 0) continue;
                    sub.TrackId = added.Max();
                    break;
                }
                if (sub.TrackId is null) AppLog.Write("subtitles.log", $"no track appeared for {sub.Label}");
            }
            return !_closed && gen == _tracksGen;
        }
        finally
        {
            _attachLock.Release();
        }
    }

    private HashSet<int> SpuTrackIds() =>
        _mediaPlayer.SpuDescription.Select(t => t.Id).Where(id => id != -1).ToHashSet();

    // Fades out the startup cover and fades in the bottom bar.
    private void Reveal()
    {
        if (_revealed) return;
        _revealed = true;
        SetBuffering(false);
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350)) { EasingFunction = new QuadraticEase() };
        fade.Completed += (_, _) => StartupCover.Visibility = Visibility.Collapsed;
        StartupCover.BeginAnimation(OpacityProperty, fade);
        Animate(BottomBar, OpacityProperty, 1, 350);
    }

    private void OnPaused(object? sender, EventArgs e) => OnUi(() =>
    {
        if (_stallHold) return; // held for the network, not paused by the user
        PlayPauseIcon.Data = (Geometry)FindResource("IconPlay");
        ShowChrome();
    });

    private void OnStopped(object? sender, EventArgs e) => OnUi(() =>
        PlayPauseIcon.Data = (Geometry)FindResource("IconPlay"));

    private void OnEndReached(object? sender, EventArgs e) => OnUi(() =>
    {
        PlayPauseIcon.Data = (Geometry)FindResource("IconPlay");
        SetBuffering(false);
        UpdateProgress(_mediaPlayer.Length, _mediaPlayer.Length);
        ShowChrome();
    });

    // libvlc reports how full its input cache is (0-100) during the initial
    // load and on every re-buffer (e.g. right after a seek).
    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e) => OnUi(() =>
    {
        if (e.Cache >= 100) SetBuffering(false);
        else SetBuffering(true, $"Buffering {e.Cache:0}%");
    });

    // ───────────────────────── Seek bar ─────────────────────────

    private void UpdateProgress(long timeMs, long lengthMs)
    {
        var fraction = lengthMs > 0 ? Math.Clamp((double)timeMs / lengthMs, 0, 1) : 0;
        RenderSeekBar(fraction);
        UpdateTimeText(timeMs, lengthMs);
    }

    private void RenderSeekBar(double fraction)
    {
        _displayFraction = fraction;
        var width = SeekArea.ActualWidth;
        SeekFill.Width = fraction * width;
        MiniProgressFill.Width = fraction * MiniProgress.ActualWidth;
        SeekBufferedFill.Width = _proxy is null ? Math.Max(_bufferedFraction, fraction) * width : 0;
        RenderCachedRanges(width);
        Canvas.SetLeft(SeekThumb, fraction * width - SeekThumb.Width / 2);
    }

    // ───── Byte → time mapping for the cached ranges ─────

    /// <summary>A seek to <paramref name="ms"/> is starting; its request will give a time anchor.</summary>
    private void ExpectTimeAnchor(long ms)
    {
        if (_proxy is null) return;
        _anchorSeekMs = ms;
        _anchorRequestId = _proxy.NewestRequest.Id;
        _anchorKeyframeMs = null;
        _anchorOldMs = _mediaPlayer.Time; // still the old position: called before the seek is applied
    }

    // VLC can't start decoding at the seek target itself, only at the
    // keyframe before it, and that keyframe is where its new request starts.
    // From there it decodes forward to the target, and the times it reports
    // meanwhile start at the keyframe. The lowest time reported after the new
    // request opened is therefore the keyframe's time, which is the right
    // partner for the request's first byte (the seek target is up to a
    // keyframe gap later).
    private void NoteKeyframeTime(long ms)
    {
        if (_anchorSeekMs is not long seekMs || _proxy is null) return;
        if (_proxy.NewestRequest.Id == _anchorRequestId) return; // seek not reading yet
        if (ms > seekMs || ms < seekMs - MaxKeyframeGapMs) return;
        // A report still from before the seek, delivered late (a +10 s skip
        // puts the old position inside the window above).
        if (Math.Abs(ms - _anchorOldMs) < 1500) return;
        if (_anchorKeyframeMs is not long known || ms < known) _anchorKeyframeMs = ms;
    }

    // Once VLC is playing from the seek target, the newest request is the
    // one it opened for that spot, so its first byte is where the keyframe
    // before the target is. (Before that, VLC may still be reading the
    // file's header or index.) A seek inside what VLC already holds makes no
    // new request, and gives no anchor.
    private void TryAddTimeAnchor()
    {
        if (_anchorSeekMs is not long seekMs || _proxy is null) return;
        var lengthMs = _mediaPlayer.Length;
        if (lengthMs <= 0 || _proxy.Length <= 0) return;
        var (id, startByte) = _proxy.NewestRequest;
        if (id == _anchorRequestId) return;
        var time = _mediaPlayer.Time;
        if (time < seekMs + 200) return; // not playing from there yet
        _anchorSeekMs = null;
        if (time > seekMs + 20_000) return; // too long ago to be sure which request it was

        // The keyframe's time when VLC reported it, otherwise the seek target
        // (off by at most one keyframe gap).
        var anchorMs = _anchorKeyframeMs ?? seekMs;
        AppLog.Write("stream.log",
            $"seek bar anchor: seek to {seekMs / 1000.0:0.0}s, keyframe at " +
            (_anchorKeyframeMs is long k ? $"{k / 1000.0:0.0}s" : "unknown (using seek time)") +
            $", byte {startByte}");
        var b = (double)startByte / _proxy.Length;
        var t = (double)anchorMs / lengthMs;
        // Sanity check: bitrate varies, but not by this much over a whole file.
        if (t <= 0 || t >= 1 || b <= 0 || Math.Abs(b - t) > 0.15) return;
        // Drop old anchors this one contradicts (and near-duplicates), keeping the map increasing.
        _timeAnchors.RemoveAll(a => Math.Abs(a.Time - t) < 0.001 || (a.Time < t) != (a.Byte < b));
        _timeAnchors.Add((b, t));
        _timeAnchors.Sort((x, y) => x.Byte.CompareTo(y.Byte));
    }

    /// <summary>A byte position (0-1 of the file) as a position on the seek bar (0-1 of the duration).</summary>
    private double ByteToTimeFraction(double b)
    {
        double prevByte = 0, prevTime = 0;
        foreach (var (anchorByte, anchorTime) in _timeAnchors)
        {
            if (b <= anchorByte) return Lerp(prevByte, prevTime, anchorByte, anchorTime, b);
            (prevByte, prevTime) = (anchorByte, anchorTime);
        }
        return Lerp(prevByte, prevTime, 1, 1, b);

        static double Lerp(double b0, double t0, double b1, double t1, double b) =>
            b1 <= b0 ? t1 : Math.Clamp(t0 + (b - b0) * (t1 - t0) / (b1 - b0), 0, 1);
    }

    // One bar per downloaded range. The ranges are exact bytes; where they
    // are drawn comes from ByteToTimeFraction.
    private void RenderCachedRanges(double width)
    {
        List<(double Start, double End)> ranges = _proxy is null ? [] : _cachedRanges;
        while (_rangeBars.Count < ranges.Count)
        {
            // No fixed Height: the bar stretches to the track's height (4 px, 7 px on hover).
            var bar = new Border { Background = SeekBufferedFill.Background, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left };
            _rangeBars.Add(bar);
            SeekBufferedRanges.Children.Add(bar);
        }
        for (var i = 0; i < _rangeBars.Count; i++)
        {
            var bar = _rangeBars[i];
            if (i >= ranges.Count) { bar.Visibility = Visibility.Collapsed; continue; }
            var start = ByteToTimeFraction(ranges[i].Start);
            var end = ByteToTimeFraction(ranges[i].End);
            bar.Visibility = Visibility.Visible;
            bar.Margin = new Thickness(start * width, 0, 0, 0);
            bar.Width = Math.Max(1, (end - start) * width);
        }
    }

    // Every 500 ms: buffered ranges for the seek bar, plus a "Buffering" /
    // "Reconnecting" indicator when the video is stuck waiting for the network.
    private void UpdateBuffered()
    {
        if (_closed) return;
        if (_proxy is null) { UpdateBufferedEstimate(); return; }

        _cachedRanges = _proxy.GetCachedRanges();
        TryAddTimeAnchor();
        if (!_scrubbing) RenderSeekBar(_displayFraction);

        var now = DateTime.UtcNow;
        var downloaded = _proxy.BytesDownloaded;
        var dt = (now - _lastSpeedSample).TotalSeconds;
        if (dt > 0)
        {
            var instant = (downloaded - _lastDownloaded) / dt;
            _speedBps = _speedBps <= 0 ? instant : _speedBps * 0.7 + instant * 0.3;
        }
        _lastDownloaded = downloaded;
        _lastSpeedSample = now;

        // VLC keeps ~1s decoded, so a short wait on the network is invisible;
        // only report it once playback itself has actually stopped moving.
        var state = _mediaPlayer.State;
        var stuck = _revealed
                    && state is VLCState.Playing or VLCState.Buffering
                    && _proxy.CurrentStall is { TotalSeconds: > 1.5 }
                    && now - _lastTimeAdvance > TimeSpan.FromSeconds(1);

        if (stuck && !_stallHold)
        {
            // Playback has run dry: hold it (VLC applies the pause as soon
            // as its blocked read returns) and remember where it froze.
            _stallHold = true;
            // Nothing has played yet (a cold start that stalls while VLC
            // fetches the index / resume point): resync to where playback
            // was opened, not to -1 (which would clamp to 0 and lose the
            // resume point).
            _resyncAtMs = _pendingSeekMs ?? (_lastSeenTime > 0 ? _lastSeenTime : _startMs);
            _dataFlowingSince = null;
            _mediaPlayer.SetPause(true);
            AppLog.Write("stream.log", $"playback stalled at {_resyncAtMs} ms - holding until data flows again");
        }
        if (_stallHold)
        {
            // Resume once the stream has been delivering again for a moment,
            // so there's a small cushion rather than another stall a second later.
            if (_proxy.CurrentStall is null)
            {
                _dataFlowingSince ??= now;
                if (now - _dataFlowingSince >= StallResumeCushion) ResumeAfterStall();
            }
            else
            {
                _dataFlowingSince = null;
            }
        }

        if (stuck || _stallHold)
        {
            var text = _proxy.NetworkState == StreamNetworkState.Reconnecting
                ? "Connection lost - reconnecting..."
                : $"Buffering...  {FormatSpeed(_speedBps)}";
            _netIndicatorShown = true;
            SetBuffering(true, text);
        }
        else if (_netIndicatorShown)
        {
            _netIndicatorShown = false;
            SetBuffering(false);
        }
    }

    private void ResumeAfterStall()
    {
        _stallHold = false;
        _lastTimeAdvance = DateTime.UtcNow; // the picture has been frozen on purpose; don't count that as a new stall
        if (_resyncAtMs is long resync)
        {
            _resyncAtMs = null;
            SeekTo(resync);
        }
        _mediaPlayer.SetPause(false);
        PlayPauseIcon.Data = (Geometry)FindResource("IconPause");
        AppLog.Write("stream.log", "data flowing again - resuming playback");
    }

    private static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond >= 1024 * 1024 ? $"{bytesPerSecond / (1024 * 1024):0.0} MB/s" : $"{bytesPerSecond / 1024:0} KB/s";

    // Without the proxy, libvlc doesn't expose which byte ranges are
    // downloaded (unlike a browser's <video>.buffered), so this estimates it:
    // bytes read since the last seek, as a share of the file size, added to
    // where that seek landed. Assumes a roughly even bitrate across the file
    // - close enough for a progress hint.
    private void UpdateBufferedEstimate()
    {
        var length = _mediaPlayer.Length;
        if (length <= 0 || _totalBytes <= 0) return;
        if (_readBytes() is not long read) return;
        if (read < _bufferBaseBytes) _bufferBaseBytes = 0; // stats were reset

        var est = (double)_bufferBaseMs / length + (double)(read - _bufferBaseBytes) / _totalBytes;
        _bufferedFraction = Math.Clamp(est, 0, 1);
        if (!_scrubbing) RenderSeekBar(_displayFraction);
    }

    private void UpdateTimeText(long timeMs, long lengthMs)
    {
        if (lengthMs <= 0) { TimeText.Text = FormatTime(timeMs); return; }
        TimeText.Text = _showRemaining
            ? "-" + FormatTime(lengthMs - timeMs)
            : $"{FormatTime(timeMs)} / {FormatTime(lengthMs)}";
    }

    private double SeekFractionAt(MouseEventArgs e) =>
        SeekArea.ActualWidth <= 0 ? 0 : Math.Clamp(e.GetPosition(SeekArea).X / SeekArea.ActualWidth, 0, 1);

    private void OnSeekMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;
        e.Handled = true;
        if (_mediaPlayer.Length <= 0) return;
        _scrubbing = true;
        SeekArea.CaptureMouse();
        Scrub(SeekFractionAt(e));
    }

    private void OnSeekMouseMove(object sender, MouseEventArgs e)
    {
        var fraction = SeekFractionAt(e);
        ShowSeekHover(fraction);
        if (_scrubbing) Scrub(fraction);
    }

    private void OnSeekMouseUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_scrubbing) return;
        _scrubbing = false;          // before releasing: ReleaseMouseCapture raises LostMouseCapture synchronously
        SeekArea.ReleaseMouseCapture();
        CommitScrub();
    }

    private void OnSeekLostCapture(object sender, MouseEventArgs e)
    {
        if (_closed) { _scrubbing = false; return; }
        if (!_scrubbing) return;     // capture stolen mid-drag (e.g. alt-tab) - commit what we have
        _scrubbing = false;
        CommitScrub();
    }

    private void Scrub(double fraction)
    {
        if (_closed) return;
        _scrubFraction = fraction;
        var length = _mediaPlayer.Length;
        RenderSeekBar(fraction);
        UpdateTimeText((long)(fraction * length), length);
        ShowSeekHover(fraction);
    }

    private void CommitScrub()
    {
        if (_closed) return;
        SeekTo((long)(_scrubFraction * _mediaPlayer.Length));
        if (!SeekArea.IsMouseOver) OnSeekMouseLeave(SeekArea, null);
    }

    private void ShowSeekHover(double fraction)
    {
        if (_closed) return;
        var length = _mediaPlayer.Length;
        if (length <= 0) return;
        var width = SeekArea.ActualWidth;
        var x = fraction * width;

        SeekHoverFill.Visibility = Visibility.Visible;
        SeekHoverFill.Width = x;

        _hoverFraction = fraction;
        SeekTooltipText.Text = FormatTime((long)(fraction * length));
        UpdateSeekPreview(fraction * length / 1000.0);
        SeekTooltip.Visibility = Visibility.Visible;
        SeekTooltip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var tipWidth = SeekTooltip.DesiredSize.Width;
        Canvas.SetLeft(SeekTooltip, Math.Clamp(x - tipWidth / 2, 0, Math.Max(width - tipWidth, 0)));
        // Grows upward: the card is taller once it has a preview frame.
        Canvas.SetTop(SeekTooltip, -(SeekTooltip.DesiredSize.Height + 6));
    }

    // The storyboard frame for this time (docs/seek-preview-thumbnails.md).
    // While its sheet is still downloading the previous frame stays up, so
    // the card doesn't jump between sizes as the cursor moves.
    private void UpdateSeekPreview(double seconds)
    {
        if (_preview is null) return;
        var hasStoryboard = _preview.TileSize is not null;
        SeekPreviewFrame.Visibility = hasStoryboard ? Visibility.Visible : Visibility.Collapsed;
        if (hasStoryboard && _preview.TileAt(seconds) is { } tile) SeekPreviewImage.Source = tile;

        var status = _preview.StatusText;
        SeekPreviewStatus.Text = status ?? "";
        SeekPreviewStatus.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // A sheet arrived or the storyboard became ready: refresh the card if it's up.
    private void OnPreviewUpdated()
    {
        if (!_closed && SeekTooltip.Visibility == Visibility.Visible) ShowSeekHover(_hoverFraction);
    }

    private void OnSeekMouseEnter(object sender, MouseEventArgs e)
    {
        Animate(SeekTrack, HeightProperty, 7, 120);
        Animate(SeekThumbScale, ScaleTransform.ScaleXProperty, 1.15, 120);
        Animate(SeekThumbScale, ScaleTransform.ScaleYProperty, 1.15, 120);
    }

    private void OnSeekMouseLeave(object sender, MouseEventArgs? e)
    {
        if (_scrubbing) return;
        Animate(SeekTrack, HeightProperty, 4, 120);
        Animate(SeekThumbScale, ScaleTransform.ScaleXProperty, 0.8, 120);
        Animate(SeekThumbScale, ScaleTransform.ScaleYProperty, 0.8, 120);
        SeekHoverFill.Visibility = Visibility.Collapsed;
        SeekTooltip.Visibility = Visibility.Collapsed;
    }

    private void OnTimeTextClick(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;
        e.Handled = true;
        _showRemaining = !_showRemaining;
        UpdateTimeText(CurrentTimeMs, _mediaPlayer.Length);
    }

    // ───────────────────────── Volume ─────────────────────────

    private void SetVolume(int volume, bool showFlash)
    {
        if (_closed) return;
        _volume = Math.Clamp(volume, 0, 100);
        if (_muted && _volume > 0) _muted = false;
        ApplyVolume();
        RenderVolume();
        if (showFlash) Flash(VolumeIconKey(), $"{_volume}%");
    }

    private void ToggleMute()
    {
        if (_closed) return;
        _muted = !_muted;
        ApplyVolume();
        RenderVolume();
        Flash(VolumeIconKey());
    }

    private void ApplyVolume()
    {
        if (_closed) return;
        _mediaPlayer.Volume = _volume;
        _mediaPlayer.Mute = _muted;
    }

    private void SaveVolume()
    {
        var settings = AppSettings.Current;
        if (settings.PlayerVolume == _volume && settings.PlayerMuted == _muted) return;
        settings.PlayerVolume = _volume;
        settings.PlayerMuted = _muted;
        settings.Save();
    }

    private string VolumeIconKey() =>
        _muted || _volume == 0 ? "IconVolumeOff" : _volume < 50 ? "IconVolumeLow" : "IconVolume";

    private void RenderVolume()
    {
        var shown = _muted ? 0 : _volume;
        VolumeFill.Width = shown / 100.0 * VolumeTrackWidth;
        Canvas.SetLeft(VolumeThumb, shown / 100.0 * VolumeTrackWidth - VolumeThumb.Width / 2);
        VolumeIcon.Data = (Geometry)FindResource(VolumeIconKey());
    }

    private int VolumeAt(MouseEventArgs e) =>
        (int)Math.Round(Math.Clamp((e.GetPosition(VolumeArea).X - 6) / VolumeTrackWidth, 0, 1) * 100);

    private void OnVolumeMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _volumeDragging = true;
        VolumeArea.CaptureMouse();
        SetVolume(VolumeAt(e), showFlash: false);
    }

    private void OnVolumeMouseMove(object sender, MouseEventArgs e)
    {
        if (_volumeDragging) SetVolume(VolumeAt(e), showFlash: false);
    }

    private void OnVolumeMouseUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _volumeDragging = false;
        VolumeArea.ReleaseMouseCapture();
        if (!VolumeGroup.IsMouseOver) OnVolumeGroupLeave(VolumeGroup, e);
    }

    private void OnVolumeGroupEnter(object sender, MouseEventArgs e) => Animate(VolumeArea, WidthProperty, VolumeAreaWidth, 150);

    private void OnVolumeGroupLeave(object sender, MouseEventArgs e)
    {
        if (_volumeDragging) return;
        Animate(VolumeArea, WidthProperty, 0, 150);
    }

    // ───────────────────────── Buttons ─────────────────────────

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlayPause(flash: false);
    private void OnSkipBackClick(object sender, RoutedEventArgs e) => Skip(-10_000);
    private void OnSkipForwardClick(object sender, RoutedEventArgs e) => Skip(10_000);
    private void OnMuteClick(object sender, RoutedEventArgs e) => ToggleMute();
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => FullscreenToggleRequested?.Invoke();
    private void OnBackClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnMiniPlayerClick(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke();
    private void OnExpandClick(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        var open = SpeedPanel.Visibility != Visibility.Visible;
        ClosePanels();
        if (open) { BuildSpeedPanel(); SpeedPanel.Visibility = Visibility.Visible; }
    }

    private void OnTracksClick(object sender, RoutedEventArgs e)
    {
        var open = TracksPanel.Visibility != Visibility.Visible;
        ClosePanels();
        if (open) { BuildTracksPanel(); TracksPanel.Visibility = Visibility.Visible; }
    }

    private bool ClosePanels()
    {
        var anyOpen = SpeedPanel.Visibility == Visibility.Visible || TracksPanel.Visibility == Visibility.Visible;
        SpeedPanel.Visibility = Visibility.Collapsed;
        TracksPanel.Visibility = Visibility.Collapsed;
        if (anyOpen) RestartHideTimer();
        return anyOpen;
    }

    private bool AnyPanelOpen =>
        SpeedPanel.Visibility == Visibility.Visible || TracksPanel.Visibility == Visibility.Visible;

    private void BuildSpeedPanel()
    {
        SpeedOptions.Children.Clear();
        foreach (var rate in Rates)
        {
            var selected = Math.Abs(rate - _rate) < 0.001f;
            var button = new Button
            {
                Style = (Style)FindResource("OptionButton"),
                Content = new TextBlock
                {
                    Text = rate == 1f ? "1x (Normal)" : $"{rate}x",
                    FontWeight = selected ? FontWeights.Bold : FontWeights.Normal,
                },
                Margin = new Thickness(2, 0, 2, 0),
            };
            if (selected) button.Foreground = Brushes.White;
            button.Click += (_, _) =>
            {
                SetRate(rate);
                ClosePanels();
            };
            SpeedOptions.Children.Add(button);
        }
    }

    private void BuildTracksPanel()
    {
        if (_closed) return;
        AudioOptions.Children.Clear();
        foreach (var track in _mediaPlayer.AudioTrackDescription)
        {
            if (track.Id == -1) continue; // "Disable" entry - not useful for audio
            var id = track.Id;
            AudioOptions.Children.Add(MakeOption(track.Name ?? $"Track {id}", _mediaPlayer.AudioTrack == id, () =>
            {
                _mediaPlayer.SetAudioTrack(id);
                _chosenAudio = id;
                BuildTracksPanel();
            }));
        }
        if (AudioOptions.Children.Count == 0)
            AudioOptions.Children.Add(MakeOption("Default", true, () => { }));

        SubtitleOptions.Children.Clear();
        SubtitleOptions.Children.Add(MakeOption("Off", _mediaPlayer.Spu == -1, () =>
        {
            _mediaPlayer.SetSpu(-1);
            _chosenSpu = -1;
            _chosenExternal = null;
            SaveSelectedSubtitle(null);
            BuildTracksPanel();
        }));
        foreach (var track in _mediaPlayer.SpuDescription)
        {
            if (track.Id == -1) continue;
            var id = track.Id;
            var external = _externalSubs.FirstOrDefault(s => s.TrackId == id);
            if (external is { Removed: true }) continue;
            if (external is null)
            {
                SubtitleOptions.Children.Add(MakeOption(track.Name ?? $"Track {id}", _mediaPlayer.Spu == id, () =>
                {
                    _mediaPlayer.SetSpu(id);
                    _chosenSpu = id;
                    _chosenExternal = null;
                    SaveSelectedSubtitle(null); // an embedded track: no saved file turns on by itself
                    BuildTracksPanel();
                }));
                continue;
            }
            SubtitleOptions.Children.Add(MakeOption(external.Label, _mediaPlayer.Spu == id, () =>
            {
                _mediaPlayer.SetSpu(id);
                _chosenSpu = null;
                _chosenExternal = external;
                if (external.Saved is { } saved) SaveSelectedSubtitle(saved.Id);
                BuildTracksPanel();
            }, onRemove: () => RemoveExternalSubtitle(external)));
        }
        SubtitleOptions.Children.Add(MakeOption("Load subtitle file…", false, LoadExternalSubtitle, isAction: true));
    }

    private Button MakeOption(string text, bool selected, Action onClick, bool isAction = false, Action? onRemove = null)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var check = new TextBlock { Text = selected ? "✓" : "", FontWeight = FontWeights.Bold };
        var label = new TextBlock
        {
            Text = text,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            FontStyle = isAction ? FontStyles.Italic : FontStyles.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 280,
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(check);
        row.Children.Add(label);
        if (onRemove is not null)
        {
            var remove = new TextBlock
            {
                Text = "✕",
                FontSize = 13,
                Margin = new Thickness(14, 0, 0, 0),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
                Background = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0)), // hit-testable (layered window)
                ToolTip = "Remove this subtitle file (from every device)",
            };
            remove.MouseEnter += (_, _) => remove.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            remove.MouseLeave += (_, _) => remove.Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
            // Handled here, so the option button underneath never sees the click.
            remove.MouseLeftButtonDown += (_, e) => { e.Handled = true; onRemove(); };
            Grid.SetColumn(remove, 2);
            row.Children.Add(remove);
        }

        var button = new Button { Style = (Style)FindResource("OptionButton"), Content = row };
        if (selected) button.Foreground = Brushes.White;
        button.Click += (_, _) => onClick();
        return button;
    }

    private void LoadExternalSubtitle()
    {
        if (_closed) return;
        var dialog = new OpenFileDialog
        {
            Filter = "Subtitle files|*.srt;*.ass;*.ssa;*.vtt|All files|*.*",
            Title = "Load subtitle file",
        };
        if (dialog.ShowDialog(this) != true) return;
        _ = LoadExternalSubtitleAsync(dialog.FileName);
    }

    // Shows the file right away, then saves it on the server (where it
    // becomes the selected one) so other devices and later plays get it.
    private async Task LoadExternalSubtitleAsync(string path)
    {
        var sub = new ExternalSub { Label = System.IO.Path.GetFileName(path), Uri = new Uri(path).AbsoluteUri };
        _externalSubs.Add(sub);
        _chosenSpu = null;
        _chosenExternal = sub;
        var upload = _subtitleSync is not null && SubtitleSync.CanSave(path) ? UploadSubtitleAsync(sub, path) : null;

        try
        {
            var gen = _tracksGen;
            // Before the first play, ApplyTracksWhenReadyAsync attaches and selects it.
            if (_tracksStarted && await AttachSubtitlesAsync(gen) && sub.TrackId is int track && _chosenExternal == sub)
                _mediaPlayer.SetSpu(track);
            if (!_closed && TracksPanel.Visibility == Visibility.Visible) BuildTracksPanel();
        }
        catch (Exception ex)
        {
            AppLog.Write("subtitles.log", $"could not attach {sub.Label}: {ex.Message}");
        }

        if (upload is null)
        {
            if (_subtitleSync is not null) ShowNotice("Only .srt, .ass, .ssa and .vtt files are saved for other devices");
            return;
        }
        await upload;
    }

    private async Task UploadSubtitleAsync(ExternalSub sub, string path)
    {
        try
        {
            var saved = await _subtitleSync!.UploadAsync(path);
            sub.Saved = saved;
            _serverSelectedId = saved.Id; // the server selects a new upload
            if (sub.Removed)
            {
                _serverSelectedId = null;
                await _subtitleSync.DeleteAsync(saved);
                return;
            }
            if (_closed) return;
            // Picked something else while it uploaded: tell the server that instead.
            if (_chosenExternal != sub && (_chosenExternal is null || _chosenExternal.Saved is not null))
                SaveSelectedSubtitle(_chosenExternal?.Saved?.Id);
            ShowNotice("Subtitle saved - it will load on every device");
        }
        catch (Exception ex)
        {
            AppLog.Write("subtitles.log", $"could not save {sub.Label} on the server: {ex.Message}");
            if (!_closed) ShowNotice($"Subtitle not saved to the server: {ex.Message}");
        }
    }

    // Tells the server which saved subtitle turns on by itself next time.
    private void SaveSelectedSubtitle(int? subtitleId)
    {
        if (_subtitleSync is null || subtitleId == _serverSelectedId) return;
        _serverSelectedId = subtitleId;
        _ = Task.Run(async () =>
        {
            try { await _subtitleSync.SelectAsync(subtitleId); }
            catch (Exception ex) { AppLog.Write("subtitles.log", $"could not save the selected subtitle: {ex.Message}"); }
        });
    }

    private void RemoveExternalSubtitle(ExternalSub sub)
    {
        if (_closed) return;
        sub.Removed = true;
        if (sub.TrackId is int track && _mediaPlayer.Spu == track) _mediaPlayer.SetSpu(-1);
        if (_chosenExternal == sub) _chosenExternal = null;
        if (sub.Saved is { } saved && _subtitleSync is not null)
        {
            if (_serverSelectedId == saved.Id) _serverSelectedId = null;
            _ = Task.Run(async () =>
            {
                try { await _subtitleSync.DeleteAsync(saved); }
                catch (Exception ex) { AppLog.Write("subtitles.log", $"could not remove subtitle {saved.Id}: {ex.Message}"); }
            });
        }
        // (Still uploading: UploadSubtitleAsync removes it once it's saved.)
        BuildTracksPanel();
    }

    // A short message under the title area, gone after a few seconds. Never
    // hides a real playback error (ShowError).
    private void ShowNotice(string message)
    {
        if (_closed || ErrorText.Visibility == Visibility.Visible && ErrorText.Tag is null) return;
        ErrorText.Text = message;
        ErrorText.Tag = "notice";
        ErrorText.Foreground = Brushes.White;
        ErrorText.Visibility = Visibility.Visible;
        _noticeTimer?.Stop();
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer?.Stop();
            if (ErrorText.Tag is not null && ErrorText.Text == message) ErrorText.Visibility = Visibility.Collapsed;
            ErrorText.Tag = null;
        };
        _noticeTimer.Start();
    }

    // ───────────────────────── Video area mouse ─────────────────────────

    private void OnVideoAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Only clicks on the bare video area - not on panels, bars or labels.
        if (!ReferenceEquals(e.OriginalSource, Root)) return;

        if (ClosePanels()) return;

        if (e.ClickCount == 2)
        {
            // The first click of the double-click already toggled playback;
            // undo that so double-click only changes fullscreen (or, in the
            // mini player, goes back to full size).
            TogglePlayPause(flash: false);
            if (_isMini) ExpandRequested?.Invoke();
            else FullscreenToggleRequested?.Invoke();
        }
        else if (e.ClickCount == 1)
        {
            // The mini player's centre button already shows the new state.
            TogglePlayPause(flash: !_isMini);
        }
    }

    private void OnVideoAreaMouseWheel(object sender, MouseWheelEventArgs e)
    {
        SetVolume(_volume + (e.Delta > 0 ? 5 : -5), showFlash: true);
    }

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        // WPF raises MouseMove on layout/cursor changes too - only react to real movement.
        var pos = e.GetPosition(Root);
        if (Math.Abs(pos.X - _lastMousePos.X) < 1 && Math.Abs(pos.Y - _lastMousePos.Y) < 1) return;
        _lastMousePos = pos;
        ShowChrome();
    }

    private void OnRootMouseLeave(object sender, MouseEventArgs e)
    {
        if (_closed) return;
        // The mini player sits over the library: get out of the way at once.
        if (CanAutoHide() || (_isMini && !AnyPanelOpen && ErrorText.Visibility != Visibility.Visible)) HideChrome();
    }

    // ───────────────────────── Auto-hide ─────────────────────────

    // The set of auto-hiding controls in use: full player or mini player.
    private FrameworkElement ActiveChrome => _isMini ? MiniChrome : Chrome;

    private bool CanAutoHide() =>
        !_closed
        && _mediaPlayer.IsPlaying
        && !_scrubbing
        && !_volumeDragging
        && !AnyPanelOpen
        && !BottomBar.IsMouseOver
        && ErrorText.Visibility != Visibility.Visible;

    private void ShowChrome()
    {
        if (_closed) return;
        if (!_chromeVisible)
        {
            _chromeVisible = true;
            ActiveChrome.IsHitTestVisible = true;
            Root.Cursor = null;
            Animate(ActiveChrome, OpacityProperty, 1, 150);
        }
        RestartHideTimer();
    }

    private void HideChrome()
    {
        if (!_chromeVisible) return;
        _chromeVisible = false;
        ActiveChrome.IsHitTestVisible = false;
        Root.Cursor = Cursors.None;
        Animate(ActiveChrome, OpacityProperty, 0, _isMini ? 150 : 300);
    }

    private void RestartHideTimer()
    {
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    // ───────────────────────── Visual feedback ─────────────────────────

    private void SetBuffering(bool visible, string? text = null)
    {
        if (!visible && !_revealed) return; // keep "Loading..." on the cover until playback is visible
        if (text is not null) BufferingText.Text = text;
        var wasVisible = BufferingPanel.Visibility == Visibility.Visible;
        if (visible == wasVisible) return;

        BufferingPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            SpinnerAnimation.Start(SpinnerRotate); // in phase with PlayerLoadingView's spinner
        }
        else
        {
            SpinnerAnimation.Stop(SpinnerRotate);
        }
    }

    private void Flash(string? iconKey, string? text = null)
    {
        FlashIcon.Data = iconKey is null ? null : (Geometry)FindResource(iconKey);
        FlashIcon.Visibility = iconKey is null ? Visibility.Collapsed : Visibility.Visible;
        FlashText.Text = text ?? "";
        FlashText.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        if (iconKey is not null && text is not null)
        {
            // Icon + text: shrink icon and put text beneath it.
            FlashIcon.Width = FlashIcon.Height = 30;
            FlashIcon.VerticalAlignment = VerticalAlignment.Top;
            FlashIcon.Margin = new Thickness(0, 18, 0, 0);
            FlashText.VerticalAlignment = VerticalAlignment.Bottom;
            FlashText.Margin = new Thickness(0, 0, 0, 16);
            FlashText.FontSize = 18;
        }
        else
        {
            FlashIcon.Width = FlashIcon.Height = 44;
            FlashIcon.VerticalAlignment = VerticalAlignment.Center;
            FlashIcon.Margin = new Thickness(0);
            FlashText.VerticalAlignment = VerticalAlignment.Center;
            FlashText.Margin = new Thickness(0);
            FlashText.FontSize = 22;
        }

        var duration = TimeSpan.FromMilliseconds(650);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        FlashBadge.BeginAnimation(OpacityProperty,
            new DoubleAnimationUsingKeyFrames
            {
                KeyFrames =
                {
                    new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250))),
                    new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(duration)),
                },
            });
        var scale = new DoubleAnimation(0.85, 1.15, duration) { EasingFunction = ease };
        FlashScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
        FlashScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double to, int ms) =>
        target.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });

    private static string FormatTime(long ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}
