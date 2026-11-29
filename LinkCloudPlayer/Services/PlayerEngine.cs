using LibVLCSharp.Shared;

namespace LinkCloudPlayer.Services;

/// <summary>
/// The one LibVLC instance used for playback, created in the background as
/// soon as the app starts and shared by every PlayerView.
///
/// Creating a LibVLC instance loads and scans all ~300 VLC plugin DLLs. That
/// takes a second or more (several seconds on a cold first launch, while
/// antivirus scans each DLL), and it used to happen on the UI thread the
/// moment Play was clicked, freezing the app with no feedback. Warming it up
/// at startup makes that cost invisible; if playback is requested before
/// it's done, the loading screen waits on <see cref="GetAsync"/>.
/// </summary>
public static class PlayerEngine
{
    private static readonly object Gate = new();
    private static Task<LibVLC>? _instance;

    /// <summary>Starts creating the instance in the background, if not already.</summary>
    public static void Warmup() => _ = GetAsync();

    public static Task<LibVLC> GetAsync()
    {
        lock (Gate)
        {
            if (_instance is null || _instance.IsFaulted || _instance.IsCanceled)
                _instance = Task.Run(Create);
            return _instance;
        }
    }

    private static LibVLC Create()
    {
        // --avcodec-hw=none: the safe default for the engine as a whole.
        // Each video then picks its decoder with a per-media option, from the
        // user's "Hardware decoding" setting (PlayerView.CreateMedia).
        // Hardware decode is the most common source of a silent native crash
        // (uncatchable by any .NET try/catch) in LibVLC-based players, so it's
        // protected by HardwareDecodingGuard, which turns it off after a crash.
        // --aout=directsound: measured on these files, Windows' default WASAPI
        // output starts ~0.5s late on a fresh player, so VLC drops and
        // flushes the first half-second of audio right after a (resumed)
        // start - an audible/visible lurch. DirectSound starts in time.
        var libVlc = new LibVLC(enableDebugLogs: false, "--avcodec-hw=none", "--no-video-title-show", "--aout=directsound");
        libVlc.Log += OnVlcLog;
        return libVlc;
    }

    // Warnings and errors only (debug level produced ~40 MB/day); AppLog
    // redacts the login token from stream URLs and caps the file size.
    private static void OnVlcLog(object? sender, LogEventArgs e)
    {
        if (e.Level < LogLevel.Warning) return;
        AppLog.Write("vlc.log", $"[{e.Level}] {e.Module}: {e.Message}");
    }
}
