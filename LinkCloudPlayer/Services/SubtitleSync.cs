using System.IO;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// The external subtitle files saved on the server for the video in one open
/// player. Loading one uploads it, so every device gets it next time; the
/// files are cached on disk (a saved subtitle never changes), so reopening a
/// video downloads nothing. Nothing here blocks playback.
/// </summary>
public sealed class SubtitleSync
{
    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "subtitles");

    private static readonly HashSet<string> Formats = new(StringComparer.OrdinalIgnoreCase) { "srt", "ass", "ssa", "vtt" };

    private readonly ApiClient _api;
    private readonly int _fileId;

    /// <summary>A saved subtitle and where its copy is on this PC.</summary>
    public sealed record Local(SavedSubtitle Subtitle, string Path);

    public SubtitleSync(ApiClient api, int fileId)
    {
        _api = api;
        _fileId = fileId;
    }

    /// <summary>Whether the server can save this file (by its extension).</summary>
    public static bool CanSave(string path) => Formats.Contains(System.IO.Path.GetExtension(path).TrimStart('.'));

    /// <summary>The saved subtitles, each with a local copy. Ones that can't be fetched are left out.</summary>
    public async Task<List<Local>> LoadAsync(CancellationToken ct = default)
    {
        var saved = await _api.GetSubtitlesAsync(_fileId, ct);
        var result = new List<Local>();
        foreach (var sub in saved)
        {
            if (!Formats.Contains(sub.Format)) continue;
            var path = CachePath(sub);
            try
            {
                if (!File.Exists(path))
                {
                    var bytes = await _api.GetSubtitleBytesAsync(_fileId, sub.Id, ct);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    await File.WriteAllBytesAsync(path + ".tmp", bytes, ct);
                    File.Move(path + ".tmp", path, overwrite: true);
                }
                result.Add(new Local(sub, path));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Write("subtitles.log", $"file {_fileId}: could not fetch subtitle {sub.Id}: {ex.Message}");
            }
        }
        RemoveStaleCache(saved);
        return result;
    }

    /// <summary>Saves a local subtitle file on the server (it becomes the selected one) and caches it.</summary>
    public async Task<SavedSubtitle> UploadAsync(string localPath, CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(localPath, ct);
        var sub = await _api.UploadSubtitleAsync(_fileId, System.IO.Path.GetFileName(localPath), bytes, ct);
        try
        {
            var path = CachePath(sub);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, ct);
        }
        catch { /* only a cache - it is downloaded next time instead */ }
        return sub;
    }

    public Task SelectAsync(int? subtitleId) => _api.SelectSubtitleAsync(_fileId, subtitleId);

    public async Task DeleteAsync(SavedSubtitle sub)
    {
        await _api.DeleteSubtitleAsync(_fileId, sub.Id);
        try { File.Delete(CachePath(sub)); } catch { /* best effort */ }
    }

    private string CachePath(SavedSubtitle sub) =>
        System.IO.Path.Combine(CacheRoot, _fileId.ToString(), $"{sub.Id}.{sub.Format.ToLowerInvariant()}");

    // Copies of subtitles removed on another device.
    private void RemoveStaleCache(List<SavedSubtitle> saved)
    {
        try
        {
            var dir = System.IO.Path.Combine(CacheRoot, _fileId.ToString());
            if (!Directory.Exists(dir)) return;
            var keep = saved.Select(CachePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(dir))
                if (!keep.Contains(file)) File.Delete(file);
        }
        catch { /* best effort */ }
    }
}
