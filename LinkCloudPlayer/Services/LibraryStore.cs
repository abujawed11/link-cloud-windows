using System.Collections.ObjectModel;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// The single in-memory source of truth for the library: the user's files as
/// <see cref="FileCard"/>s, with their media info and watch progress applied.
/// Views bind to <see cref="Cards"/> and listen to <see cref="Changed"/>, so
/// the hero, Continue Watching, My List and the grid all refresh together.
/// Watch state (resume points, watched, favourite) comes from the server via
/// <see cref="ProgressSync"/>.
///
/// Thumbnails and media info come from the server (docs/library-thumbnails.md):
/// <see cref="ThumbnailCache"/> loads the images, <see cref="MediaInfoSync"/>
/// reports files the server is still working on.
///
/// Must be used from the UI thread.
/// Later phases add lists here.
/// </summary>
public sealed class LibraryStore : IDisposable
{
    private readonly ApiClient _api;
    private readonly ThumbnailCache _thumbnails;
    private readonly ProgressSync _sync;
    private readonly Dictionary<int, FileCard> _byId = [];
    private bool _importTried;

    public LibraryStore(ApiClient api, ThumbnailCache thumbnails, ProgressSync sync)
    {
        _api = api;
        _thumbnails = thumbnails;
        _sync = sync;
        _thumbnails.ThumbnailLoaded += OnThumbnailLoaded;
        _sync.StateChanged += OnStateChanged;
    }

    /// <summary>All files, newest first.</summary>
    public ObservableCollection<FileCard> Cards { get; } = [];

    public bool IsLoaded { get; private set; }

    /// <summary>The set of files, or what's known about them, changed (reload, progress, removal).</summary>
    public event Action? Changed;

    /// <summary>One card's thumbnail or media info (duration, languages) arrived.</summary>
    public event Action<FileCard>? CardUpdated;

    public FileCard? Find(int fileId) => _byId.GetValueOrDefault(fileId);

    /// <summary>Cards with a resume point, most recently watched first.</summary>
    public IEnumerable<FileCard> ContinueWatching =>
        Cards.Where(c => c.HasProgress).OrderByDescending(c => c.Progress!.UpdatedAt);

    /// <summary>"My List": favourites, newest first.</summary>
    public IEnumerable<FileCard> Favorites => Cards.Where(c => c.IsFavorite);

    /// <summary>Reloads the file list from the server. Throws on failure, leaving the old list in place.</summary>
    public async Task RefreshAsync()
    {
        var files = await _api.GetFilesAsync(includeState: true);
        if (!_importTried && ProgressSync.HasLegacyProgress)
        {
            _importTried = true;
            if (await ImportLegacyProgressAsync(files)) files = await _api.GetFilesAsync(includeState: true);
        }
        _sync.Load(files, replaceAll: true);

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

    /// <summary>
    /// The old local progress.json, uploaded once (feature-roadmap.md,
    /// section 4). True if anything was imported. A failure is only logged:
    /// the file stays, and the next start tries again.
    /// </summary>
    private async Task<bool> ImportLegacyProgressAsync(List<FileItem> files)
    {
        try
        {
            return await _sync.ImportLegacyAsync(files.Select(f => f.Id).ToHashSet()) > 0;
        }
        catch (Exception ex)
        {
            App.LogToFile("LibraryStore: importing local resume points", ex);
            return false;
        }
    }

    /// <summary>Re-reads every card's watch state (e.g. after coming back from the player).</summary>
    public void ReloadProgress()
    {
        foreach (var card in Cards) card.ApplyState(_sync.Get(card.File.Id));
        Changed?.Invoke();
    }

    /// <summary>"Remove from Continue Watching". Returns what was removed, for Undo.</summary>
    public WatchProgress? RemoveProgress(FileCard card)
    {
        var removed = card.Progress;
        _sync.ClearProgress(card.File.Id);
        ApplyAndNotify([card]);
        return removed;
    }

    public void RestoreProgress(FileCard card, WatchProgress progress)
    {
        _sync.RestoreProgress(card.File.Id, progress);
        ApplyAndNotify([card]);
    }

    /// <summary>Mark as watched / unwatched (clears the resume point either way).</summary>
    public void SetWatched(IReadOnlyCollection<FileCard> cards, bool watched)
    {
        foreach (var card in cards) _sync.SetWatched(card.File.Id, watched);
        ApplyAndNotify(cards);
    }

    /// <summary>Adds to or removes from My List.</summary>
    public void SetFavorite(IReadOnlyCollection<FileCard> cards, bool favorite)
    {
        foreach (var card in cards) _sync.SetFavorite(card.File.Id, favorite);
        ApplyAndNotify(cards);
    }

    private void ApplyAndNotify(IEnumerable<FileCard> cards)
    {
        foreach (var card in cards) card.ApplyState(_sync.Get(card.File.Id));
        Changed?.Invoke();
    }

    // Another PC's newer state arrived in a server response.
    private void OnStateChanged(int fileId)
    {
        if (_byId.TryGetValue(fileId, out var card)) ApplyAndNotify([card]);
    }

    public ApiClient Api => _api;

    /// <summary>Cached thumbnail for any file, including ones not in the library (Trash).</summary>
    public System.Windows.Media.ImageSource? ThumbnailFor(FileItem file) =>
        _byId.TryGetValue(file.Id, out var card) && card.Thumbnail is not null
            ? card.Thumbnail
            : _thumbnails.TryGet(file);

    /// <summary>"Refresh thumbnail": the server reads the file and makes its thumbnail again.</summary>
    public async Task RegenerateMediaInfoAsync(FileCard card)
    {
        var file = await _api.RegenerateMediaInfoAsync(card.File.Id);
        card.File.MediaStatus = file.MediaStatus;
        card.File.MediaError = file.MediaError;
        card.NotifyMediaChanged();
        CardUpdated?.Invoke(card); // MediaInfoSync starts following it
    }

    // ───────── Rename / Trash (Phase 1) ─────────

    /// <summary>Sets the display name (null = back to the original name).</summary>
    public async Task RenameAsync(FileCard card, string? displayName)
    {
        var updated = await _api.RenameAsync(card.File.Id, displayName);
        card.UpdateFile(updated);
        Changed?.Invoke();
    }

    /// <summary>Puts files into a show by hand, or takes them out (PLAN.md, "Series").</summary>
    public async Task SetSeriesAsync(IReadOnlyCollection<SeriesAssignment> items)
    {
        if (items.Count == 0) return;
        var files = await _api.SetSeriesAsync(items);
        foreach (var file in files)
        {
            if (!_byId.TryGetValue(file.Id, out var card)) continue;
            file.State = card.File.State; // the answer has no watch state
            card.UpdateFile(file);
        }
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
            var restored = await _api.BulkAsync("restore", fileIds);
            await UpsertAsync(restored); // fetches just those rows; raises Changed
            return;
        }
        Changed?.Invoke();
    }

    // ───────── Live updates (SSE_PLAN.md section 6.3) ─────────
    // Applied in place, never by clearing the list, so scrolling, the
    // selection and open menus are left alone.

    private static readonly TimeSpan LiveBatchDelay = TimeSpan.FromMilliseconds(500);
    private readonly Dictionary<int, LibraryEvent> _pendingUpserts = [];
    private System.Windows.Threading.DispatcherTimer? _liveTimer;
    private bool _flushing;
    private bool _disposed;

    /// <summary>New files from a download, HLS stream or upload arrived live (for the "Added" toast).</summary>
    public event Action<IReadOnlyList<FileCard>>? FilesArrived;

    /// <summary>
    /// One <c>library</c> event from <see cref="LiveEvents"/>. Removals apply at
    /// once (nothing to fetch); additions and renames are collected for
    /// <see cref="LiveBatchDelay"/> and fetched together, so a bulk restore of
    /// 50 files is one request. Ignored until the first full load.
    /// </summary>
    public void ApplyLiveEvent(LibraryEvent ev)
    {
        if (!IsLoaded || _disposed) return;
        if (ev.Type == "removed")
        {
            Remove(ev.FileIds);
            return;
        }
        if (ev.Type is not ("added" or "updated")) return;
        foreach (var id in ev.FileIds)
        {
            // Keep the event that's worth a toast if the same id comes twice.
            if (!_pendingUpserts.TryGetValue(id, out var had) || !had.IsNewFile) _pendingUpserts[id] = ev;
        }
        if (_liveTimer is null)
        {
            _liveTimer = new System.Windows.Threading.DispatcherTimer { Interval = LiveBatchDelay };
            _liveTimer.Tick += async (_, _) =>
            {
                _liveTimer!.Stop();
                await FlushUpsertsAsync();
            };
        }
        _liveTimer.Stop(); // restart: wait for the burst to end
        _liveTimer.Start();
    }

    private async Task FlushUpsertsAsync()
    {
        if (_flushing || _disposed || _pendingUpserts.Count == 0) return;
        _flushing = true;
        var batch = new Dictionary<int, LibraryEvent>(_pendingUpserts);
        _pendingUpserts.Clear();
        try
        {
            var arrived = await UpsertAsync(batch.Keys.ToList());
            var toast = arrived.Where(c => batch.TryGetValue(c.File.Id, out var ev) && ev.IsNewFile).ToList();
            if (toast.Count > 0) FilesArrived?.Invoke(toast);
        }
        catch (Exception ex)
        {
            // Offline or server busy: the next reconnect / Refresh catches up.
            App.LogToFile("LibraryStore: live update", ex);
        }
        finally
        {
            _flushing = false;
            // Events that came in while fetching.
            if (_pendingUpserts.Count > 0 && !_disposed) _liveTimer?.Start();
        }
    }

    /// <summary>
    /// Fetches these files and adds or updates their cards; ids the server
    /// doesn't return (deleted or trashed meanwhile) are removed. Returns the
    /// cards that are new to the library.
    /// </summary>
    public async Task<List<FileCard>> UpsertAsync(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0) return [];
        var files = await _api.GetFilesAsync(ids, includeState: true);
        if (_disposed) return [];
        _sync.Load(files, replaceAll: false);

        var added = new List<FileCard>();
        foreach (var file in files)
        {
            var isNew = !_byId.ContainsKey(file.Id);
            var card = Upsert(file);
            if (isNew) added.Add(card);
        }
        var returned = files.Select(f => f.Id).ToHashSet();
        RemoveCards(ids.Where(id => !returned.Contains(id)).Select(Find).OfType<FileCard>(), notify: false);
        Changed?.Invoke();
        return added;
    }

    /// <summary>Drops these files' cards. Ids it doesn't have are ignored.</summary>
    public void Remove(IReadOnlyCollection<int> ids)
    {
        var cards = ids.Select(Find).OfType<FileCard>().ToList();
        if (cards.Count > 0) RemoveCards(cards);
    }

    /// <summary>
    /// Catch-up after the live stream was down: the whole list again, applied
    /// in place (unlike <see cref="RefreshAsync"/>, which rebuilds it).
    /// Throws on failure, leaving the list as it was.
    /// </summary>
    public async Task ReconcileAsync()
    {
        if (!IsLoaded) return;
        var files = await _api.GetFilesAsync(includeState: true);
        if (_disposed) return;
        _sync.Load(files, replaceAll: true);
        foreach (var file in files) Upsert(file);
        var live = files.Select(f => f.Id).ToHashSet();
        RemoveCards(Cards.Where(c => !live.Contains(c.File.Id)).ToList(), notify: false);
        Changed?.Invoke();
    }

    // Adds a new card in newest-first position, or refreshes the existing one
    // (row, watch state, thumbnail if it changed).
    private FileCard Upsert(FileItem file)
    {
        if (!_byId.TryGetValue(file.Id, out var card)) return Insert(file);
        card.UpdateFile(file);
        card.ApplyState(_sync.Get(file.Id));
        _thumbnails.Request(card);
        return card;
    }

    private void RemoveCards(IEnumerable<FileCard> cards, bool notify = true)
    {
        foreach (var card in cards.ToList())
        {
            card.IsSelected = false;
            Cards.Remove(card);
            _byId.Remove(card.File.Id);
        }
        if (notify) Changed?.Invoke();
    }

    /// <summary>Adds (or replaces) one file, keeping newest-first order.</summary>
    private FileCard Insert(FileItem file)
    {
        if (_byId.TryGetValue(file.Id, out var existing))
        {
            existing.UpdateFile(file);
            return existing;
        }
        _sync.Load([file], replaceAll: false);
        var card = CreateCard(file);
        var index = 0;
        while (index < Cards.Count && Cards[index].File.CreatedAt >= file.CreatedAt) index++;
        Cards.Insert(index, card);
        _byId[file.Id] = card;
        return card;
    }

    private FileCard CreateCard(FileItem file)
    {
        var card = new FileCard(file);
        card.ApplyState(_sync.Get(file.Id));
        _thumbnails.Request(card);
        return card;
    }

    /// <summary>A file's thumbnail / media info status changed (from <see cref="MediaInfoSync"/>).</summary>
    public void ApplyMediaInfo(MediaStatusItem item)
    {
        if (!_byId.TryGetValue(item.Id, out var card)) return;
        var file = card.File;
        if (file.MediaStatus == item.Status && file.MediaError == item.Error
            && file.ThumbGeneratedAt == item.ThumbGeneratedAt && (item.Status != "ready" || file.MediaInfo is not null)) return;
        file.MediaStatus = item.Status;
        file.MediaError = item.Error;
        if (item.Status == "ready")
        {
            file.MediaInfo = item.Info;
            file.DurationMs = item.DurationMs;
            file.ThumbGeneratedAt = item.ThumbGeneratedAt;
            _thumbnails.Request(card);
        }
        card.NotifyMediaChanged();
        CardUpdated?.Invoke(card);
    }

    /// <summary>A file's seek-bar preview status changed (from <see cref="StoryboardService"/>).</summary>
    public void ApplyStoryboard(StoryboardStatusItem item)
    {
        if (!_byId.TryGetValue(item.Id, out var card)) return;
        var file = card.File;
        if (file.StoryboardStatus == item.Status && file.StoryboardProgress == item.Progress
            && file.StoryboardError == item.Error) return;
        file.StoryboardStatus = item.Status;
        file.StoryboardProgress = item.Progress;
        file.StoryboardError = item.Error;
        card.NotifyStoryboardChanged();
        CardUpdated?.Invoke(card);
    }

    private void OnThumbnailLoaded(FileCard card)
    {
        if (_byId.TryGetValue(card.File.Id, out var current) && ReferenceEquals(current, card)) CardUpdated?.Invoke(card);
    }

    public void Dispose()
    {
        _disposed = true;
        _liveTimer?.Stop();
        _pendingUpserts.Clear();
        _thumbnails.ThumbnailLoaded -= OnThumbnailLoaded;
        _sync.StateChanged -= OnStateChanged;
    }
}
