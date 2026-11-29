using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LibVLCSharp.Shared;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views;

namespace LinkCloudPlayer;

/// <summary>
/// The app shell: swaps between the login screen, the library, and the
/// player - all inside this one window.
/// </summary>
public partial class MainWindow : Window
{
    private ApiClient? _apiClient;
    private LibraryView? _library;
    private MediaInfoService? _mediaInfo;
    private readonly WatchProgressStore _progress = new();
    private CancellationTokenSource? _openCts;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Closed += (_, _) => _mediaInfo?.Dispose();
        ShowLogin();
    }

    private void ShowLogin()
    {
        var login = new LoginView();
        login.LoggedIn += (apiClient, user) => ShowLibrary(apiClient, user);
        RootContent.Content = login;
    }

    private void ShowLibrary(ApiClient apiClient, User user)
    {
        _apiClient = apiClient;
        _mediaInfo?.Dispose();
        _mediaInfo = new MediaInfoService(apiClient.BuildStreamUrl);

        _library = new LibraryView(apiClient, user, _mediaInfo, _progress);
        _library.PlayRequested += OpenPlayer;
        _library.LoggedOut += () =>
        {
            CredentialStore.Clear();
            _mediaInfo?.Dispose();
            _mediaInfo = null;
            _library = null;
            ShowLogin();
        };
        RootContent.Content = _library;
    }

    // Shows a loading screen straight away, then gets the player engine
    // (normally already warmed up at startup) and the local stream cache
    // ready in the background, and only then swaps in the real player.
    private async void OpenPlayer(FileItem file, string title, long startMs)
    {
        if (_apiClient is null) return;
        _openCts?.Cancel();
        var cts = _openCts = new CancellationTokenSource();
        if (_mediaInfo is not null) _mediaInfo.Paused = true; // keep bandwidth for playback

        var loading = new PlayerLoadingView(title);
        loading.CancelRequested += () =>
        {
            cts.Cancel();
            if (ReferenceEquals(RootContent.Content, loading)) ReturnToLibrary();
        };
        RootContent.Content = loading;
        Title = $"{title} - Link Cloud Player";

        var originUrl = _apiClient.BuildStreamUrl(file.Id);
        LibVLC libVlc;
        StreamCacheProxy? proxy = null;
        try
        {
            var engineTask = PlayerEngine.GetAsync();
            var proxyTask = StartProxyAsync(originUrl, cts.Token);
            libVlc = await engineTask;
            proxy = await proxyTask;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            App.LogToFile("OpenPlayer", ex);
            if (ReferenceEquals(RootContent.Content, loading))
                loading.ShowError($"Couldn't start the player: {ex.Message}");
            return;
        }

        // Backed out (or picked something else) while this was loading.
        if (cts.IsCancellationRequested || !ReferenceEquals(RootContent.Content, loading))
        {
            proxy?.Dispose();
            return;
        }

        var player = new PlayerView(file, title, libVlc, originUrl, proxy, startMs, _progress);
        player.CloseRequested += () =>
        {
            player.Shutdown(); // saves progress before the library re-reads it
            ReturnToLibrary();
        };
        RootContent.Content = player;
    }

    // The local caching proxy (see StreamCacheProxy). If it can't start -
    // server unreachable, no Range support, disk full - playback falls back
    // to VLC streaming the server URL directly.
    private static async Task<StreamCacheProxy?> StartProxyAsync(string originUrl, CancellationToken ct)
    {
        try
        {
            return await StreamCacheProxy.StartAsync(originUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Write("stream.log", $"stream cache unavailable, streaming directly: {ex.Message}");
            return null;
        }
    }

    private void ReturnToLibrary()
    {
        RootContent.Content = _library;
        Title = "Link Cloud Player";
        if (_mediaInfo is not null) _mediaInfo.Paused = false;
        _library?.OnReturnedFromPlayer();
    }

    // Windows 10 (20H1+) / 11: dark caption bar so it matches the app.
    private void UseDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var enabled = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref enabled, sizeof(int));
        }
        catch { /* purely cosmetic */ }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
