using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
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
    private ThumbnailCache? _thumbnails;
    private MediaInfoSync? _mediaInfoSync;
    private LibraryStore? _store;
    private DownloadManager? _downloads;
    private ProgressSync? _sync;
    private StoryboardService? _storyboards;
    private LiveEvents? _live;
    private CancellationTokenSource? _openCts;
    private PlayerView? _player;     // the open player (full size or mini), once it has loaded
    private string _playerTitle = "";

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => UseDarkTitleBar();
        Closed += (_, _) =>
        {
            _downloads?.CancelAll();
            _live?.Dispose();
            _thumbnails?.Dispose();
            _mediaInfoSync?.Dispose();
            _storyboards?.Dispose();
            _sync?.Dispose(); // anything not yet sent stays queued on disk for next time
        };
        Activated += (_, _) => CatchUpIfStreamWasDown();
        // Thumbnails now come from the server; drop the old per-PC cache.
        ThumbnailCache.DeleteOldCache();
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
        _thumbnails?.Dispose();
        _thumbnails = new ThumbnailCache(apiClient);
        _mediaInfoSync?.Dispose();
        _storyboards?.Dispose();
        _store?.Dispose();
        _sync?.Dispose();
        _sync = new ProgressSync(apiClient, user.Id, () => TryRenewSessionAsync(apiClient));
        _store = new LibraryStore(apiClient, _thumbnails, _sync);
        _storyboards = new StoryboardService(apiClient, _store);
        _mediaInfoSync = new MediaInfoSync(apiClient, _store);
        StartLiveEvents(apiClient, _store);

        _downloads?.CancelAll();
        _downloads = new DownloadManager(apiClient, () => TryRenewSessionAsync(apiClient));

        _library = new LibraryView(user, _store, Toasts, Dialogs, _downloads, _storyboards);
        _library.PlayRequested += OpenPlayer;
        _library.LoggedOut += () =>
        {
            ClosePlayer();
            CredentialStore.Clear();
            _live?.Dispose();
            _live = null;
            _downloads?.CancelAll();
            _downloads = null;
            _storyboards?.Dispose();
            _storyboards = null;
            _store?.Dispose();
            _store = null;
            _sync?.Dispose();
            _sync = null;
            _mediaInfoSync?.Dispose();
            _mediaInfoSync = null;
            _thumbnails?.Dispose();
            _thumbnails = null;
            _library = null;
            ShowLogin();
        };
        RootContent.Content = _library;
        RootContent.Visibility = Visibility.Visible;
    }

    // Live library updates (SSE_PLAN.md section 6.4 in the link-cloud repo).
    // Events that arrive before the first library load are ignored by the
    // store; that load already has them.
    private void StartLiveEvents(ApiClient apiClient, LibraryStore store)
    {
        _live?.Dispose();
        var live = _live = new LiveEvents(apiClient, () => TryRenewSessionAsync(apiClient));
        live.LibraryChanged += store.ApplyLiveEvent;
        // Seek-preview status by event; polling only while the stream is down.
        _storyboards?.AttachLiveEvents(live);
        // Events sent while the stream was down are lost: reload once to catch up.
        live.Connected += reconnect =>
        {
            if (reconnect) _ = CatchUpAsync(store);
        };
        live.Start();
    }

    // The window came back to the front after the stream had been down a
    // while (sleep, network change): catch up now rather than waiting for the
    // reconnect.
    private void CatchUpIfStreamWasDown()
    {
        if (_live?.DownSinceUtc is DateTime since && DateTime.UtcNow - since > TimeSpan.FromSeconds(30) && _store is not null)
            _ = CatchUpAsync(_store);
    }

    private static async Task CatchUpAsync(LibraryStore store)
    {
        try
        {
            await store.ReconcileAsync();
        }
        catch (Exception ex)
        {
            // Still offline: the next reconnect (or Refresh) tries again.
            App.LogToFile("Live updates: catch-up refresh", ex);
        }
    }

    // Shows a loading screen straight away, then gets the player engine
    // (normally already warmed up at startup) and the local stream cache
    // ready in the background, and only then swaps in the real player.
    //
    // Smoothness:
    //  - nothing slow runs on the UI thread while the loading screen is up
    //    (the proxy's HTTP probe and disk setup run on the thread pool), so
    //    it appears at once and its spinner never hitches;
    //  - the loading screen stays up until the player's own startup cover
    //    (which looks identical, spinner in phase) has drawn on top of it,
    //    so there is no blank frame or jump at the handoff.
    private async void OpenPlayer(FileItem file, string title, long startMs)
    {
        if (_apiClient is null || _sync is null) return;
        var sync = _sync;
        // Picked something else while the mini player was playing: that one
        // stops (its progress is saved) and this one opens full size.
        ClosePlayer();
        var cts = _openCts = new CancellationTokenSource();

        // The loading screen and, later, the player share one container, so
        // the player can be added (hidden) underneath before the loading
        // screen is removed. Moving either into a different parent would
        // unload it - for PlayerView that means shutting playback down.
        var stage = new Grid();
        var loading = new PlayerLoadingView(title);
        loading.CancelRequested += () =>
        {
            cts.Cancel();
            if (ReferenceEquals(PlayerLayer.Content, stage)) ReturnToLibrary();
        };
        stage.Children.Add(loading);
        PlayerLayer.Content = stage;
        RootContent.Visibility = Visibility.Hidden; // stays loaded, out of sight and keyboard reach
        _playerTitle = title;
        Title = $"{title} - Link Cloud Player";

        var originUrl = _apiClient.BuildStreamUrl(file.Id);
        LibVLC libVlc;
        StreamCacheProxy? proxy = null;
        var apiClient = _apiClient;
        var proxyTask = Task.Run(() => StartProxyAsync(originUrl, ct => RenewStreamUrlAsync(apiClient, file.Id), cts.Token));
        try
        {
            libVlc = await PlayerEngine.GetAsync();
            proxy = await proxyTask;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            App.LogToFile("OpenPlayer", ex);
            // The engine failed; don't leave a started proxy downloading in the background.
            _ = proxyTask.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); },
                TaskScheduler.Default);
            if (ReferenceEquals(PlayerLayer.Content, stage))
                loading.ShowError($"Couldn't start the player: {ex.Message}");
            return;
        }

        // Backed out (or picked something else) while this was loading.
        if (cts.IsCancellationRequested || !ReferenceEquals(PlayerLayer.Content, stage))
        {
            proxy?.Dispose();
            return;
        }

        // Hidden (not Collapsed): it is laid out and loaded, so its controls
        // overlay opens and draws its cover, but the native video surface
        // stays hidden until the loading screen is gone.
        var preview = new StoryboardPreview(apiClient, _storyboards, file); // owned by the player from here
        var subtitles = new SubtitleSync(apiClient, file.Id);
        var player = new PlayerView(file, title, libVlc, () => apiClient.BuildStreamUrl(file.Id), proxy, startMs, sync, preview, subtitles)
        {
            Visibility = Visibility.Hidden,
        };
        player.CloseRequested += () =>
        {
            if (ReferenceEquals(_player, player)) ReturnToLibrary();
        };
        player.MinimizeRequested += () =>
        {
            if (ReferenceEquals(_player, player)) ShowMiniPlayer();
        };
        player.ExpandRequested += () =>
        {
            if (ReferenceEquals(_player, player)) ExpandPlayer();
        };
        player.Ready += () =>
        {
            stage.Children.Remove(loading);
            player.Visibility = Visibility.Visible;
        };
        stage.Children.Insert(0, player);
        _player = player;
    }

    // The local caching proxy (see StreamCacheProxy). If it can't start -
    // server unreachable, no Range support, disk full - playback falls back
    // to VLC streaming the server URL directly.
    private static async Task<StreamCacheProxy?> StartProxyAsync(string originUrl,
        Func<CancellationToken, Task<string?>> renewUrl, CancellationToken ct)
    {
        try
        {
            return await StreamCacheProxy.StartAsync(originUrl, renewUrl, ct);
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

    // Called by the stream cache (on a background thread) when the server
    // rejects the stream URL mid-playback - normally because the login token
    // in it expired. If the session really has expired, signs in again with
    // the saved login (only possible if "remember me" was used), which
    // refreshes the token cookie that BuildStreamUrl reads. Null = can't.
    private static async Task<string?> RenewStreamUrlAsync(ApiClient apiClient, int fileId) =>
        await TryRenewSessionAsync(apiClient) ? apiClient.BuildStreamUrl(fileId) : null;

    // True if the session is valid, signing in again with the saved login
    // (only there if "remember me" was used) when it has expired.
    private static async Task<bool> TryRenewSessionAsync(ApiClient apiClient)
    {
        try
        {
            if (await apiClient.MeAsync() is not null) return true;
            var saved = CredentialStore.Load();
            if (saved is null
                || !Uri.TryCreate(saved.ServerUrl, UriKind.Absolute, out var savedUri)
                || Uri.Compare(savedUri, apiClient.BaseUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
                return false;
            await apiClient.LoginAsync(saved.Email, saved.Password);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("stream.log", $"session renew failed: {ex.Message}");
            return false;
        }
    }

    private void ReturnToLibrary()
    {
        var wasMini = _player?.IsMini == true;
        ClosePlayer();
        Title = "Link Cloud Player";
        // From the mini player the library was already showing: just refresh
        // its progress bars, without jumping the scroll position back.
        if (wasMini) _library?.OnPlayerProgressChanged();
        else _library?.OnReturnedFromPlayer();
    }

    // Stops the player (saving its progress) or an open still loading, and
    // shows the library again.
    private void ClosePlayer()
    {
        _openCts?.Cancel();
        _player?.Shutdown(); // saves progress before the library re-reads it
        _player = null;
        PlayerLayer.Content = null;
        RootContent.Visibility = Visibility.Visible;
        Toasts.Margin = new Thickness(0, 0, 24, 24);
    }

    // Shrinks the player into the bottom-right corner and brings the library
    // back, playback carrying on.
    private void ShowMiniPlayer()
    {
        if (_player is null) return;
        _player.SetMini(true);
        RootContent.Visibility = Visibility.Visible;
        // The video draws over everything in the window: keep toasts above it.
        Toasts.Margin = new Thickness(0, 0, PlayerView.MiniMargin,
            PlayerView.MiniMargin + PlayerView.MiniHeight + 12);
        Title = "Link Cloud Player";
        _library?.OnReturnedFromPlayer();
    }

    private void ExpandPlayer()
    {
        if (_player is null) return;
        RootContent.Visibility = Visibility.Hidden;
        _player.SetMini(false);
        Toasts.Margin = new Thickness(0, 0, 24, 24);
        Title = $"{_playerTitle} - Link Cloud Player";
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
