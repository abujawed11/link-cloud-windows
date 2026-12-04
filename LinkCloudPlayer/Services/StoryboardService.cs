using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Seek-bar preview ("storyboard") status for the whole app
/// (docs/seek-preview-thumbnails.md). The server makes storyboards in the
/// background; while any file is queued or being made, this polls
/// GET /api/files/storyboards/active every few seconds and pushes the status
/// into the library cards and to any open player. Polling stops as soon as
/// nothing is in progress.
/// </summary>
public sealed class StoryboardService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly ApiClient _api;
    private readonly LibraryStore _store;
    private readonly DispatcherTimer _timer;
    // Files we're waiting on: polled by id so we also learn how they ended.
    private readonly HashSet<int> _watching = [];
    private bool _polling;
    private bool _disposed;

    /// <summary>A file's storyboard status changed (UI thread).</summary>
    public event Action<StoryboardStatusItem>? StatusChanged;

    public StoryboardService(ApiClient api, LibraryStore store)
    {
        _api = api;
        _store = store;
        _timer = new DispatcherTimer { Interval = PollInterval };
        _timer.Tick += async (_, _) => await PollAsync();
        _store.Changed += WatchBusyCards;
        WatchBusyCards();
    }

    /// <summary>Videos that have no storyboard yet (or a failed one): "Generate missing".</summary>
    public int MissingCount =>
        _store.Cards.Count(c => c.File.IsVideo && c.File.StoryboardStatus is "none" or "failed");

    /// <summary>Generate now / Retry / Regenerate one video.</summary>
    public async Task GenerateAsync(FileCard card, bool force)
    {
        var file = await _api.GenerateStoryboardAsync(card.File.Id, force);
        Apply(new StoryboardStatusItem
        {
            Id = file.Id, Status = file.StoryboardStatus, Progress = file.StoryboardProgress, Error = file.StoryboardError,
        });
    }

    /// <summary>Queues every video without a storyboard. Returns how many.</summary>
    public async Task<int> GenerateMissingAsync()
    {
        var queued = await _api.GenerateMissingStoryboardsAsync();
        if (queued > 0) await PollAsync(); // picks up every newly queued file
        return queued;
    }

    // After a library (re)load: follow any file the server is still working on.
    private void WatchBusyCards()
    {
        foreach (var card in _store.Cards)
            if (card.File.StoryboardBusy) _watching.Add(card.File.Id);
        UpdateTimer();
    }

    private async Task PollAsync()
    {
        if (_polling || _disposed) return;
        _polling = true;
        try
        {
            var asked = _watching.ToList();
            var items = await _api.GetStoryboardStatusAsync(asked);
            var seen = new HashSet<int>();
            foreach (var item in items)
            {
                seen.Add(item.Id);
                Apply(item);
            }
            // Asked about but not returned: deleted or trashed meanwhile.
            foreach (var id in asked) if (!seen.Contains(id)) _watching.Remove(id);
        }
        catch (Exception ex)
        {
            // Offline or server busy: try again next tick.
            App.LogToFile("StoryboardService: poll", ex);
        }
        finally
        {
            _polling = false;
            UpdateTimer();
        }
    }

    private void Apply(StoryboardStatusItem item)
    {
        if (item.Status is "queued" or "processing") _watching.Add(item.Id);
        else _watching.Remove(item.Id);
        _store.ApplyStoryboard(item);
        StatusChanged?.Invoke(item);
        UpdateTimer();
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
    }
}
