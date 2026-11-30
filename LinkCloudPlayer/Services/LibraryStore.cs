using System.Collections.ObjectModel;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// The single in-memory source of truth for the library: the user's files as
/// <see cref="FileCard"/>s, with their media info and watch progress applied.
/// Views bind to <see cref="Cards"/> and listen to <see cref="Changed"/>, so
/// the hero, Continue Watching and the grid all refresh together.
///
/// Must be used from the UI thread (MediaInfoService already raises
/// InfoReady there).
/// Later phases add server-side state, lists and trash here.
/// </summary>
public sealed class LibraryStore : IDisposable
{
    private readonly ApiClient _api;
    private readonly MediaInfoService _mediaInfo;
    private readonly WatchProgressStore _progress;
    private readonly Dictionary<int, FileCard> _byId = [];

    public LibraryStore(ApiClient api, MediaInfoService mediaInfo, WatchProgressStore progress)
    {
        _api = api;
        _mediaInfo = mediaInfo;
        _progress = progress;
        _mediaInfo.InfoReady += OnInfoReady;
    }

    /// <summary>All files, newest first.</summary>
    public ObservableCollection<FileCard> Cards { get; } = [];

    public bool IsLoaded { get; private set; }

    /// <summary>The set of files, or what's known about them, changed (reload, progress, removal).</summary>
    public event Action? Changed;

    /// <summary>One card's media info (thumbnail, duration, languages) arrived.</summary>
    public event Action<FileCard>? CardUpdated;

    public FileCard? Find(int fileId) => _byId.GetValueOrDefault(fileId);

    /// <summary>Cards with a resume point, most recently watched first.</summary>
    public IEnumerable<FileCard> ContinueWatching =>
        Cards.Where(c => c.HasProgress).OrderByDescending(c => c.Progress!.UpdatedAt);

    /// <summary>Reloads the file list from the server. Throws on failure, leaving the old list in place.</summary>
    public async Task RefreshAsync()
    {
        var files = await _api.GetFilesAsync();

        Cards.Clear();
        _byId.Clear();
        foreach (var file in files.OrderByDescending(f => f.CreatedAt))
        {
            var card = new FileCard(file) { Progress = _progress.Get(file.Id) };
            var info = _mediaInfo.GetCached(file);
            if (info is not null) ApplyInfo(card, info);
            if (card.IsPlayable && MediaInfoService.NeedsGeneration(info)) _mediaInfo.Enqueue(file);
            Cards.Add(card);
            _byId[file.Id] = card;
        }
        IsLoaded = true;
        Changed?.Invoke();
    }

    /// <summary>Re-reads every card's resume point (e.g. after coming back from the player).</summary>
    public void ReloadProgress()
    {
        foreach (var card in Cards) card.Progress = _progress.Get(card.File.Id);
        Changed?.Invoke();
    }

    /// <summary>"Remove from Continue Watching". Returns what was removed, for Undo.</summary>
    public WatchProgress? RemoveProgress(FileCard card)
    {
        var removed = card.Progress;
        _progress.Remove(card.File.Id);
        card.Progress = null;
        Changed?.Invoke();
        return removed;
    }

    public void RestoreProgress(FileCard card, WatchProgress progress)
    {
        _progress.Restore(card.File.Id, progress);
        card.Progress = progress;
        Changed?.Invoke();
    }

    private static void ApplyInfo(FileCard card, MediaInfo info)
    {
        card.Info = info;
        card.Thumbnail = MediaInfoService.LoadImage(info.ThumbnailPath);
    }

    private void OnInfoReady(int fileId, MediaInfo info)
    {
        if (!_byId.TryGetValue(fileId, out var card)) return;
        ApplyInfo(card, info);
        CardUpdated?.Invoke(card);
    }

    public void Dispose() => _mediaInfo.InfoReady -= OnInfoReady;
}
