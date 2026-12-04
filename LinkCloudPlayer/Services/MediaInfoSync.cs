using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Follows files whose thumbnail and media info the server is still making
/// (docs/library-thumbnails.md): while any card is queued or processing, this
/// polls GET /api/files/media-info/active every few seconds and hands the
/// results to <see cref="LibraryStore.ApplyMediaInfo"/>, so new thumbnails
/// appear without a refresh. Polling stops when nothing is in progress.
/// </summary>
public sealed class MediaInfoSync : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(4);

    private readonly ApiClient _api;
    private readonly LibraryStore _store;
    private readonly DispatcherTimer _timer;
    // Files we're waiting on: polled by id so we also learn how they ended.
    private readonly HashSet<int> _watching = [];
    private bool _polling;
    private bool _disposed;

    public MediaInfoSync(ApiClient api, LibraryStore store)
    {
        _api = api;
        _store = store;
        _timer = new DispatcherTimer { Interval = PollInterval };
        _timer.Tick += async (_, _) => await PollAsync();
        _store.Changed += WatchBusyCards;
        _store.CardUpdated += WatchIfBusy;
        WatchBusyCards();
    }

    // After a library (re)load: follow any file the server is still working on.
    private void WatchBusyCards()
    {
        foreach (var card in _store.Cards)
            if (card.File.MediaBusy) _watching.Add(card.File.Id);
        UpdateTimer();
    }

    // e.g. "Refresh thumbnail" just queued it.
    private void WatchIfBusy(FileCard card)
    {
        if (!card.File.MediaBusy) return;
        _watching.Add(card.File.Id);
        UpdateTimer();
    }

    private async Task PollAsync()
    {
        if (_polling || _disposed) return;
        _polling = true;
        try
        {
            // The server takes up to 200 ids per call. Busy files come back
            // anyway; finished ones drop out of _watching, so files beyond the
            // first 200 get their turn on later polls (e.g. during the backfill).
            var asked = _watching.Take(200).ToList();
            var items = await _api.GetMediaInfoStatusAsync(asked);
            var seen = new HashSet<int>();
            foreach (var item in items)
            {
                seen.Add(item.Id);
                if (item.Status is "queued" or "processing") _watching.Add(item.Id);
                else _watching.Remove(item.Id);
                _store.ApplyMediaInfo(item);
            }
            // Asked about but not returned: deleted or trashed meanwhile.
            foreach (var id in asked) if (!seen.Contains(id)) _watching.Remove(id);
        }
        catch (Exception ex)
        {
            // Offline or server busy: try again next tick.
            App.LogToFile("MediaInfoSync: poll", ex);
        }
        finally
        {
            _polling = false;
            UpdateTimer();
        }
    }

    private void UpdateTimer()
    {
        if (_disposed) return;
        if (_watching.Count > 0 && !_timer.IsEnabled) _timer.Start();
        else if (_watching.Count == 0 && _timer.IsEnabled) _timer.Stop();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _store.Changed -= WatchBusyCards;
        _store.CardUpdated -= WatchIfBusy;
    }
}
