using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// The seek-bar preview frames for the video in one open player
/// (docs/seek-preview-thumbnails.md). Loads the storyboard manifest once the
/// server says it's ready (also if that happens mid-playback), then the
/// sprite sheets: the one under the cursor first, the rest in the
/// background. Sheets are cached on disk, so reopening a video costs nothing.
/// Nothing here ever blocks playback; until a frame is available the seek bar
/// just shows the time.
/// </summary>
public sealed class StoryboardPreview : IDisposable
{
    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "storyboards");
    private const int MaxCachedTiles = 600;

    private readonly ApiClient _api;
    private readonly StoryboardService? _service;
    private readonly int _fileId;
    private readonly CancellationTokenSource _cts = new();
    private string _status;
    private int _progress;

    private StoryboardManifest? _manifest;
    private string? _cacheDir;
    private BitmapSource?[] _sheets = [];
    private readonly HashSet<int> _loading = [];
    private readonly Dictionary<int, ImageSource> _tiles = [];
    private bool _manifestLoading;

    /// <summary>Something changed (a sheet arrived, the status moved). UI thread.</summary>
    public event Action? Updated;

    public StoryboardPreview(ApiClient api, StoryboardService? service, FileItem file)
    {
        _api = api;
        _service = service;
        _fileId = file.Id;
        _status = file.StoryboardStatus;
        _progress = file.StoryboardProgress;
        if (_service is not null) _service.StatusChanged += OnStatusChanged;
        if (_status == "ready") _ = LoadManifestAsync();
    }

    /// <summary>Tile width/height in pixels once a storyboard is loaded (for layout).</summary>
    public (int Width, int Height)? TileSize => _manifest is { } m ? (m.TileWidth, m.TileHeight) : null;

    /// <summary>Shown under the time while the storyboard is being made; null otherwise.</summary>
    public string? StatusText => _status switch
    {
        "processing" => $"Previews {_progress}%",
        "queued" => "Previews queued",
        _ => null,
    };

    /// <summary>The frame for this time, or null if there's none (yet). Starts loading its sheet if needed.</summary>
    public ImageSource? TileAt(double seconds)
    {
        if (_manifest is not { } m) return null;
        var index = m.IndexAt(seconds);
        if (_tiles.TryGetValue(index, out var tile)) return tile;

        var sheetNo = m.SheetOf(index);
        var sheet = _sheets[sheetNo];
        if (sheet is null)
        {
            _ = LoadSheetAsync(sheetNo); // cursor first; the background pass fills the rest
            return null;
        }

        var rect = m.TileRect(index);
        if (rect.X + rect.Width > sheet.PixelWidth || rect.Y + rect.Height > sheet.PixelHeight) return null;
        var cropped = new CroppedBitmap(sheet, rect);
        cropped.Freeze();
        if (_tiles.Count >= MaxCachedTiles) _tiles.Clear();
        _tiles[index] = cropped;
        return cropped;
    }

    private void OnStatusChanged(StoryboardStatusItem item)
    {
        if (item.Id != _fileId) return;
        _status = item.Status;
        _progress = item.Progress;
        if (_status == "ready")
        {
            // Regenerated while open, or just finished: load the (new) manifest.
            _ = LoadManifestAsync(reload: _manifest is not null);
        }
        Updated?.Invoke();
    }

    private async Task LoadManifestAsync(bool reload = false)
    {
        if (_manifestLoading) return;
        _manifestLoading = true;
        try
        {
            var manifest = await _api.GetStoryboardManifestAsync(_fileId, _cts.Token);
            if (manifest is not { IsValid: true } || _cts.IsCancellationRequested) return;
            if (reload && _manifest?.GeneratedAt == manifest.GeneratedAt) return;

            _cacheDir = Path.Combine(CacheRoot, $"{_fileId}_{manifest.GeneratedAt.ToUniversalTime().Ticks}");
            DeleteOldCaches();
            _manifest = manifest;
            _sheets = new BitmapSource?[manifest.Sheets];
            _tiles.Clear();
            _loading.Clear();
            Updated?.Invoke();
            await PrefetchAllAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.LogToFile($"StoryboardPreview: manifest for file {_fileId}", ex);
        }
        finally
        {
            _manifestLoading = false;
        }
    }

    // One sheet after another, so hovering anywhere soon has a frame.
    private async Task PrefetchAllAsync()
    {
        var sheets = _sheets;
        for (var i = 0; i < sheets.Length && !_cts.IsCancellationRequested; i++)
        {
            if (!ReferenceEquals(sheets, _sheets)) return; // a newer storyboard took over
            await LoadSheetAsync(i);
        }
    }

    private async Task LoadSheetAsync(int n)
    {
        if (_manifest is null || _cacheDir is null || n < 0 || n >= _sheets.Length) return;
        if (_sheets[n] is not null || !_loading.Add(n)) return;
        var sheets = _sheets;
        var cacheDir = _cacheDir;
        var path = Path.Combine(cacheDir, $"{n}.jpg");
        try
        {
            var bitmap = await Task.Run(async () =>
            {
                byte[] bytes;
                if (File.Exists(path)) bytes = await File.ReadAllBytesAsync(path, _cts.Token);
                else
                {
                    bytes = await _api.GetStoryboardSheetAsync(_fileId, n, _cts.Token);
                    try
                    {
                        Directory.CreateDirectory(cacheDir);
                        await File.WriteAllBytesAsync(path, bytes, _cts.Token);
                    }
                    catch (IOException) { /* cache is optional */ }
                }
                return Decode(bytes);
            }, _cts.Token);
            if (!ReferenceEquals(sheets, _sheets)) return;
            sheets[n] = bitmap;
            Updated?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.LogToFile($"StoryboardPreview: sheet {n} of file {_fileId}", ex);
            try { File.Delete(path); } catch { /* a bad cached copy: fetch again next time */ }
        }
        finally
        {
            if (ReferenceEquals(sheets, _sheets)) _loading.Remove(n);
        }
    }

    private static BitmapSource Decode(byte[] bytes)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // Earlier generations of this video's storyboard (regenerated since).
    private void DeleteOldCaches()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            foreach (var dir in Directory.GetDirectories(CacheRoot, $"{_fileId}_*"))
                if (!string.Equals(dir, _cacheDir, StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            App.LogToFile("StoryboardPreview: cleaning old caches", ex);
        }
    }

    public void Dispose()
    {
        if (_service is not null) _service.StatusChanged -= OnStatusChanged;
        _cts.Cancel();
    }
}
