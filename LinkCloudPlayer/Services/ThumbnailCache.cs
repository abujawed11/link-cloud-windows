using System.IO;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Library thumbnails, made once by the server (docs/library-thumbnails.md).
/// Each image is downloaded once per PC and kept on disk at
/// %LocalAppData%\LinkCloudPlayer\thumbnails\&lt;fileId&gt;_&lt;generatedAt ticks&gt;.jpg,
/// so a regenerated thumbnail gets a new name and the old one is deleted.
/// Lookups go memory → disk → server; downloads run a few at a time in the
/// background, in the order cards asked for them (newest first).
/// </summary>
public sealed class ThumbnailCache : IDisposable
{
    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "thumbnails");

    // MediaInfoService (removed) kept its thumbnails and probe results here.
    private static readonly string OldCacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "cache");

    private const int Workers = 4;

    private readonly ApiClient _api;
    private readonly Dispatcher _dispatcher;
    private readonly Channel<FileCard> _queue = Channel.CreateUnbounded<FileCard>();
    private readonly Dictionary<string, ImageSource> _memory = [];
    private readonly HashSet<string> _pending = [];
    private readonly CancellationTokenSource _cts = new();

    /// <summary>A card's thumbnail was set (UI thread).</summary>
    public event Action<FileCard>? ThumbnailLoaded;

    public ThumbnailCache(ApiClient api)
    {
        _api = api;
        _dispatcher = Dispatcher.CurrentDispatcher;
        Directory.CreateDirectory(CacheDir);
        for (var i = 0; i < Workers; i++) _ = Task.Run(WorkerAsync);
    }

    private static string? Key(FileItem file) =>
        file.ThumbGeneratedAt is { } at ? $"{file.Id}_{at.ToUniversalTime().Ticks}" : null;

    private static string PathFor(string key) => Path.Combine(CacheDir, key + ".jpg");

    /// <summary>
    /// Gives the card its thumbnail: at once from memory, otherwise loaded
    /// (disk or server) in the background. A file without one is cleared.
    /// UI thread.
    /// </summary>
    public void Request(FileCard card)
    {
        var key = Key(card.File);
        if (key is null)
        {
            if (card.Thumbnail is not null) card.Thumbnail = null;
            return;
        }
        if (_memory.TryGetValue(key, out var image))
        {
            if (!ReferenceEquals(card.Thumbnail, image)) card.Thumbnail = image;
            return;
        }
        if (_pending.Add(key)) _queue.Writer.TryWrite(card);
    }

    /// <summary>
    /// A thumbnail right now if it's in memory or on disk (the Trash panel,
    /// which shows files that aren't in the library). Null otherwise; it is
    /// then fetched in the background for next time.
    /// </summary>
    public ImageSource? TryGet(FileItem file)
    {
        var key = Key(file);
        if (key is null) return null;
        if (_memory.TryGetValue(key, out var image)) return image;
        var path = PathFor(key);
        if (File.Exists(path) && Decode(File.ReadAllBytes(path)) is { } loaded)
        {
            _memory[key] = loaded;
            return loaded;
        }
        if (_pending.Add(key)) _queue.Writer.TryWrite(new FileCard(file));
        return null;
    }

    private async Task WorkerAsync()
    {
        var token = _cts.Token;
        try
        {
            await foreach (var card in _queue.Reader.ReadAllAsync(token))
            {
                var file = card.File;
                var key = Key(file);
                if (key is null) continue;
                ImageSource? image = null;
                try
                {
                    image = await LoadAsync(file, key, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Offline, or the server lost it: the card keeps its
                    // placeholder; the next library load asks again.
                    App.LogToFile($"ThumbnailCache({file.Id})", ex);
                }

                _ = _dispatcher.BeginInvoke(() =>
                {
                    _pending.Remove(key);
                    if (image is null) return;
                    _memory[key] = image;
                    // Only if the card still wants this version (not regenerated meanwhile).
                    if (Key(card.File) != key) return;
                    card.Thumbnail = image;
                    ThumbnailLoaded?.Invoke(card);
                });
            }
        }
        catch (OperationCanceledException) { /* disposed */ }
    }

    private async Task<ImageSource?> LoadAsync(FileItem file, string key, CancellationToken token)
    {
        var path = PathFor(key);
        if (File.Exists(path))
        {
            var cached = Decode(await File.ReadAllBytesAsync(path, token));
            if (cached is not null) return cached;
            File.Delete(path); // corrupt: fetch it again
        }

        var bytes = await _api.GetThumbnailAsync(file.Id, file.ThumbGeneratedAt!.Value, token);
        if (bytes is null) return null;
        var image = Decode(bytes);
        if (image is null) return null;

        var tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes, token);
        File.Move(tmp, path, overwrite: true);
        DeleteOtherVersions(file.Id, path);
        return image;
    }

    private static void DeleteOtherVersions(int fileId, string keep)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(CacheDir, $"{fileId}_*.jpg"))
                if (!string.Equals(old, keep, StringComparison.OrdinalIgnoreCase)) File.Delete(old);
        }
        catch { /* tidy-up only */ }
    }

    private static ImageSource? Decode(byte[] bytes)
    {
        try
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
        catch
        {
            return null;
        }
    }

    /// <summary>Deletes the old per-PC thumbnail cache of the removed MediaInfoService. Never throws.</summary>
    public static void DeleteOldCache() => Task.Run(() =>
    {
        try
        {
            if (Directory.Exists(OldCacheDir)) Directory.Delete(OldCacheDir, recursive: true);
        }
        catch { /* try again next start */ }
    });

    public void Dispose()
    {
        _cts.Cancel();
        _queue.Writer.TryComplete();
    }
}
