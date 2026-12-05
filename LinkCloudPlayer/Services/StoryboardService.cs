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
///
/// While the live stream (<see cref="LiveEvents"/>) is connected, the server's
/// `storyboard` events update the status instead (SSE_PLAN.md step 4) and the
/// 3 s polling pauses. A slow 30 s check stays on as a safety net, because a
/// job can end without a final event (the worker restarted, or the file was
/// deleted mid-way). When the stream drops, 3 s polling takes over again.
/// </summary>
public sealed class StoryboardService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SafetyPollInterval = TimeSpan.FromSeconds(30);

    private readonly ApiClient _api;
    private readonly LibraryStore _store;
    private readonly DispatcherTimer _timer;
    // Files we're waiting on: polled by id so we also learn how they ended.
    private readonly HashSet<int> _watching = [];
    private bool _polling;
    private bool _disposed;
    private LiveEvents? _live;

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

    /// <summary>
    /// Follows <paramref name="live"/>: its storyboard events update the status
    /// and slow polling down while it is connected. Pass null to go back to
    /// polling only (the stream was disposed).
    /// </summary>
    public void AttachLiveEvents(LiveEvents? live)
    {
        if (_disposed || ReferenceEquals(live, _live)) return;
        DetachLiveEvents();
        _live = live;
        if (live is not null)
        {
            live.StoryboardChanged += OnLiveStoryboard;
            live.Connected += OnLiveConnected;
            live.Disconnected += OnLiveDisconnected;
        }
        UpdateTimer();
    }

    private void DetachLiveEvents()
    {
        if (_live is null) return;
        _live.StoryboardChanged -= OnLiveStoryboard;
        _live.Connected -= OnLiveConnected;
        _live.Disconnected -= OnLiveDisconnected;
        _live = null;
    }

    private bool LiveConnected => _live?.IsConnected == true;

    private void OnLiveStoryboard(StoryboardStatusItem item)
    {
        if (_disposed) return;
        // Only files the library knows; events can arrive before the first load.
        if (_store.Cards.Any(c => c.File.Id == item.Id)) Apply(item);
    }

    // Events sent while the stream was down are lost: check once now, then
    // let events (plus the slow safety check) carry on.
    private void OnLiveConnected(bool reconnect)
    {
        if (_disposed) return;
        UpdateTimer();
        if (reconnect && _watching.Count > 0) _ = PollAsync();
    }

    // Back to 3 s polling straight away.
    private void OnLiveDisconnected()
    {
        if (_disposed) return;
        UpdateTimer();
        if (_watching.Count > 0) _ = PollAsync();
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
        var interval = LiveConnected ? SafetyPollInterval : PollInterval;
        if (_timer.Interval != interval) _timer.Interval = interval; // also restarts a running timer
        if (_watching.Count > 0 && !_timer.IsEnabled) _timer.Start();
        else if (_watching.Count == 0 && _timer.IsEnabled) _timer.Stop();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        DetachLiveEvents();
        _store.Changed -= WatchBusyCards;
    }
}
