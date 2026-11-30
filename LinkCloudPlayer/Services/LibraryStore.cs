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
            var card = CreateCard(file);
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

    public ApiClient Api => _api;

    /// <summary>Cached thumbnail for any file, including ones not in the library (Trash).</summary>
    public System.Windows.Media.ImageSource? ThumbnailFor(FileItem file) =>
        _byId.TryGetValue(file.Id, out var card) && card.Thumbnail is not null
            ? card.Thumbnail
            : MediaInfoService.LoadImage(_mediaInfo.GetCached(file)?.ThumbnailPath);

    // ───────── Rename / Trash (Phase 1) ─────────

    /// <summary>Sets the display name (null = back to the original name).</summary>
    public async Task RenameAsync(FileCard card, string? displayName)
    {
        var updated = await _api.RenameAsync(card.File.Id, displayName);
        card.UpdateFile(updated);
        Changed?.Invoke();
    }

    /// <summary>Moves the cards to the Trash. Returns the ones the server actually trashed.</summary>
    public async Task<List<FileCard>> TrashAsync(IReadOnlyCollection<FileCard> cards)
    {
        if (cards.Count == 0) return [];
        List<int> ids;
        if (cards.Count == 1)
        {
            await _api.DeleteFileAsync(cards.First().File.Id);
            ids = [cards.First().File.Id];
        }
        else
        {
            ids = await _api.BulkAsync("trash", cards.Select(c => c.File.Id));
        }
        var removed = cards.Where(c => ids.Contains(c.File.Id)).ToList();
        RemoveCards(removed);
        return removed;
    }

    /// <summary>Deletes for good, skipping the Trash.</summary>
    public async Task DeletePermanentlyAsync(IReadOnlyCollection<FileCard> cards)
    {
        if (cards.Count == 0) return;
        if (cards.Count == 1) await _api.DeleteFileAsync(cards.First().File.Id, permanent: true);
        else await _api.BulkAsync("delete", cards.Select(c => c.File.Id));
        RemoveCards(cards);
    }

    /// <summary>Takes files out of the Trash and puts them back in the library.</summary>
    public async Task RestoreAsync(IReadOnlyCollection<int> fileIds)
    {
        if (fileIds.Count == 0) return;
        if (fileIds.Count == 1)
        {
            var file = await _api.RestoreAsync(fileIds.First());
            Insert(file);
        }
        else
        {
            await _api.BulkAsync("restore", fileIds);
            await RefreshAsync(); // simplest way to get the restored files' full rows
            return;
        }
        Changed?.Invoke();
    }

    private void RemoveCards(IEnumerable<FileCard> cards)
    {
        foreach (var card in cards.ToList())
        {
            card.IsSelected = false;
            Cards.Remove(card);
            _byId.Remove(card.File.Id);
        }
        Changed?.Invoke();
    }

    /// <summary>Adds (or replaces) one file, keeping newest-first order.</summary>
    private FileCard Insert(FileItem file)
    {
        if (_byId.TryGetValue(file.Id, out var existing))
        {
            existing.UpdateFile(file);
            return existing;
        }
        var card = CreateCard(file);
        var index = 0;
        while (index < Cards.Count && Cards[index].File.CreatedAt >= file.CreatedAt) index++;
        Cards.Insert(index, card);
        _byId[file.Id] = card;
        return card;
    }

    private FileCard CreateCard(FileItem file)
    {
        var card = new FileCard(file) { Progress = _progress.Get(file.Id) };
        var info = _mediaInfo.GetCached(file);
        if (info is not null) ApplyInfo(card, info);
        if (card.IsPlayable && MediaInfoService.NeedsGeneration(info)) _mediaInfo.Enqueue(file);
        return card;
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
