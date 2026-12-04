using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>A resume point, as the cards and the resume prompt show it.</summary>
public class WatchProgress
{
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    /// <summary>When it was last watched; orders Continue Watching.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Worth offering "Resume": past the first 30s and not basically finished.</summary>
    public bool IsResumable => PositionMs >= 30_000 && (DurationMs <= 0 || PositionMs < DurationMs * 0.95);

    public double Fraction => DurationMs > 0 ? Math.Clamp((double)PositionMs / DurationMs, 0, 1) : 0;
}

/// <summary>
/// Watch state on the server (feature-roadmap.md, Phase 2): resume points,
/// watched and favourite. Replaces the old local-only WatchProgressStore.
///
/// Every change is applied to the local copy at once (so the UI never waits
/// on the network) and queued for the server. While playing, a resume point
/// is queued at most every ~15s, plus on pause, seek and close. The queue is
/// kept on disk per server and user
/// (%LocalAppData%\LinkCloudPlayer\&lt;server&gt;\&lt;user id&gt;\pending-state.json),
/// so changes made while the server is unreachable are sent when it is back -
/// on the next retry (every 30s), the next library refresh, or the next start.
/// The server keeps the newest resume point (last-write-wins on the client's
/// timestamp), so a late offline write can't overwrite a newer one.
///
/// Must be used from the UI thread.
/// </summary>
public sealed class ProgressSync : IDisposable
{
    private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const double WatchedFraction = 0.95;
    private const int ImportBatchSize = 150; // keeps each request under the server's 32 KB body limit

    private static readonly string AppFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LinkCloudPlayer");

    /// <summary>The old local-only resume points (before Phase 2).</summary>
    private static readonly string LegacyPath = Path.Combine(AppFolder, "progress.json");

    private readonly ApiClient _api;
    private readonly Func<Task<bool>> _renewSession;
    private readonly string _pendingPath;
    private readonly Dictionary<int, FileState> _states = [];
    private readonly Dictionary<int, PendingChange> _pending;
    private readonly Dictionary<int, DateTime> _lastQueued = [];
    private readonly DispatcherTimer _retryTimer;
    private bool _sending;
    private bool _disposed;

    /// <param name="renewSession">Signs in again when the session expired; false = can't.</param>
    public ProgressSync(ApiClient api, int userId, Func<Task<bool>> renewSession)
    {
        _api = api;
        _renewSession = renewSession;
        var server = string.Concat(api.BaseUri.Authority.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ':' ? '_' : ch));
        _pendingPath = Path.Combine(AppFolder, server, userId.ToString(), "pending-state.json");
        _pending = LoadPending();

        _retryTimer = new DispatcherTimer { Interval = RetryInterval };
        _retryTimer.Tick += (_, _) => Kick();
        if (_pending.Count > 0) _retryTimer.Start();
    }

    /// <summary>
    /// A file's state changed because of the server, not this PC (e.g. a newer
    /// resume point from another PC came back in a response).
    /// </summary>
    public event Action<int>? StateChanged;

    /// <summary>Changes not yet confirmed by the server.</summary>
    public int PendingCount => _pending.Count;

    public FileState? Get(int fileId) => _states.GetValueOrDefault(fileId);

    // ───────────────────────── Loading ─────────────────────────

    /// <summary>
    /// Takes the server's state from a fresh file list. Queued changes that
    /// haven't reached the server yet are laid on top, so they don't flicker
    /// back to the old value.
    /// </summary>
    public void Load(IEnumerable<FileItem> files, bool replaceAll)
    {
        if (replaceAll) _states.Clear();
        foreach (var file in files)
        {
            var state = file.State?.Clone() ?? new FileState();
            if (_pending.TryGetValue(file.Id, out var change)) ApplyPending(state, change);
            _states[file.Id] = state;
        }
        Kick(); // the server answered, so it's worth sending anything queued
    }

    // ───────────────────────── Changes ─────────────────────────

    /// <summary>
    /// The player's current position. Applied locally every time; sent at
    /// most every ~15s unless <paramref name="force"/> (pause, seek, close).
    /// Past 95% the file counts as watched and its resume point is cleared.
    /// </summary>
    public void ReportPosition(int fileId, long positionMs, long durationMs, bool force = false)
    {
        var now = Now();
        var state = GetOrCreate(fileId);
        var hadResumePoint = state.PositionMs > 0;
        ApplyProgress(state, positionMs, durationMs, now, null);

        var finishedNow = hadResumePoint && state.PositionMs == 0;
        if (force || finishedNow || !_lastQueued.TryGetValue(fileId, out var last) || now - last >= SendInterval)
            QueueProgress(fileId, positionMs, durationMs, now, null);
    }

    /// <summary>Played to the end.</summary>
    public void MarkFinished(int fileId, long durationMs)
    {
        if (durationMs > 0) ReportPosition(fileId, durationMs, durationMs, force: true);
        else SetWatched(fileId, true);
    }

    /// <summary>"Remove from Continue Watching": clears the resume point, keeps watched/favourite.</summary>
    public void ClearProgress(int fileId)
    {
        var now = Now();
        ApplyProgress(GetOrCreate(fileId), 0, 0, now, null);
        QueueProgress(fileId, 0, 0, now, null);
    }

    /// <summary>Undo of <see cref="ClearProgress"/>: puts the resume point back in its old place in Continue Watching.</summary>
    public void RestoreProgress(int fileId, WatchProgress progress)
    {
        var now = Now();
        ApplyProgress(GetOrCreate(fileId), progress.PositionMs, progress.DurationMs, now, progress.UpdatedAt);
        QueueProgress(fileId, progress.PositionMs, progress.DurationMs, now, progress.UpdatedAt);
    }

    /// <summary>Mark as watched / unwatched. Either way the resume point is cleared.</summary>
    public void SetWatched(int fileId, bool watched)
    {
        var now = Now();
        var state = GetOrCreate(fileId);
        ApplyWatched(state, watched, now);

        var change = GetPendingChange(fileId);
        change.Watched = watched;
        change.FlagsAt = now;
        change.HasProgress = false; // older than this, so the server would ignore it anyway
        change.Version++;
        SavePending();
        Kick();
    }

    public void SetFavorite(int fileId, bool favorite)
    {
        GetOrCreate(fileId).Favorite = favorite;
        var change = GetPendingChange(fileId);
        change.Favorite = favorite;
        change.FlagsAt = Now();
        change.Version++;
        SavePending();
        Kick();
    }

    private void QueueProgress(int fileId, long positionMs, long durationMs, DateTime at, DateTime? lastWatchedAt)
    {
        var change = GetPendingChange(fileId);
        change.HasProgress = true;
        change.PositionMs = positionMs;
        change.DurationMs = durationMs;
        change.ProgressAt = at;
        change.LastWatchedAt = lastWatchedAt;
        change.Version++;
        _lastQueued[fileId] = at;
        SavePending();
        Kick();
    }

    // Same rules as the server (backend/src/controllers/stateController.js).
    private static void ApplyProgress(FileState state, long positionMs, long durationMs, DateTime at, DateTime? lastWatchedAt)
    {
        var finished = durationMs > 0 && positionMs >= durationMs * WatchedFraction;
        if (finished) state.Watched = true;
        state.PositionMs = finished ? 0 : positionMs;
        if (durationMs > 0) state.DurationMs = durationMs;
        if (positionMs > 0) state.LastWatchedAt = lastWatchedAt ?? at;
        state.ProgressUpdatedAt = at;
    }

    private static void ApplyWatched(FileState state, bool watched, DateTime at)
    {
        state.Watched = watched;
        state.PositionMs = 0;
        if (state.ProgressUpdatedAt is null || state.ProgressUpdatedAt < at) state.ProgressUpdatedAt = at;
        if (watched) state.LastWatchedAt ??= at;
    }

    private static void ApplyPending(FileState state, PendingChange change)
    {
        // Flags first, then the resume point - the order they are sent in.
        if (change.Watched is bool watched) ApplyWatched(state, watched, change.FlagsAt);
        if (change.Favorite is bool favorite) state.Favorite = favorite;
        if (change.HasProgress && (state.ProgressUpdatedAt is null || change.ProgressAt >= state.ProgressUpdatedAt))
            ApplyProgress(state, change.PositionMs, change.DurationMs, change.ProgressAt, change.LastWatchedAt);
    }

    private FileState GetOrCreate(int fileId)
    {
        if (!_states.TryGetValue(fileId, out var state)) _states[fileId] = state = new FileState();
        return state;
    }

    private PendingChange GetPendingChange(int fileId)
    {
        if (!_pending.TryGetValue(fileId, out var change)) _pending[fileId] = change = new PendingChange();
        return change;
    }

    // The server stores milliseconds; matching that keeps timestamps comparable.
    private static DateTime Now()
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
    }

    // ───────────────────────── Sending ─────────────────────────

    /// <summary>Sends whatever is queued, unless a send is already running.</summary>
    public void Kick()
    {
        if (_sending || _disposed || _pending.Count == 0) return;
        _ = SendQueuedAsync();
    }

    private async Task SendQueuedAsync()
    {
        _sending = true;
        try
        {
            while (!_disposed && _pending.Count > 0)
            {
                var (fileId, current) = _pending.First();
                var sent = current.Copy();
                FileState? server;
                try
                {
                    server = await SendAsync(fileId, sent);
                }
                catch (ApiException ex) when (IsPermanent(ex))
                {
                    // The file is gone (deleted, or trashed) or the server
                    // refused the values: retrying won't help.
                    App.LogToFile($"ProgressSync: dropped change for file {fileId}", ex);
                    server = null;
                }
                catch (Exception ex)
                {
                    // Offline, timed out, signed out, or a server without the
                    // Phase 2 endpoints: keep it queued and try again later.
                    AppLog.Write("sync.log", $"state sync for file {fileId} failed, will retry: {ex.Message}");
                    _retryTimer.Start();
                    return;
                }

                if (_disposed) return;
                if (_pending.TryGetValue(fileId, out var now))
                {
                    if (now.Version == sent.Version) _pending.Remove(fileId);
                    else if (now.FlagsAt == sent.FlagsAt) { now.Watched = null; now.Favorite = null; } // flags went through
                }
                SavePending();
                if (server is not null) Adopt(fileId, server);
            }
            _retryTimer.Stop();
        }
        finally
        {
            _sending = false;
        }
    }

    private static bool IsPermanent(ApiException ex) =>
        ex.StatusCode == HttpStatusCode.BadRequest
        || ex.StatusCode == HttpStatusCode.NotFound && ex.ServerMessage == "File not found";

    private async Task<FileState?> SendAsync(int fileId, PendingChange change)
    {
        FileState? result = null;
        await WithSessionAsync(async ct =>
        {
            if (change.Watched is not null || change.Favorite is not null)
                result = await _api.PatchStateAsync(fileId, change.Watched, change.Favorite, change.FlagsAt, ct);
            if (change.HasProgress)
                result = await _api.PutProgressAsync(fileId, change.PositionMs, change.DurationMs,
                    change.ProgressAt, change.LastWatchedAt, ct);
        });
        return result;
    }

    /// <summary>Runs a request, signing in again once if the session has expired.</summary>
    private async Task WithSessionAsync(Func<CancellationToken, Task> request)
    {
        using (var cts = new CancellationTokenSource(RequestTimeout))
        {
            try
            {
                await request(cts.Token);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (!await _renewSession()) throw;
            }
        }
        using var retry = new CancellationTokenSource(RequestTimeout);
        await request(retry.Token);
    }

    /// <summary>
    /// Takes what the server answered where it is newer than this PC's copy:
    /// another PC's later resume point, or flags changed elsewhere.
    /// </summary>
    private void Adopt(int fileId, FileState server)
    {
        var local = GetOrCreate(fileId);
        var changed = false;
        var pending = _pending.GetValueOrDefault(fileId);

        if (server.ProgressUpdatedAt is DateTime serverAt
            && (local.ProgressUpdatedAt is null || serverAt > local.ProgressUpdatedAt.Value.AddMilliseconds(1))
            && pending?.HasProgress != true)
        {
            local.PositionMs = server.PositionMs;
            local.DurationMs = server.DurationMs;
            local.LastWatchedAt = server.LastWatchedAt;
            local.ProgressUpdatedAt = server.ProgressUpdatedAt;
            local.Watched = server.Watched;
            changed = true;
        }
        if (pending?.Watched is null && local.Watched != server.Watched && server.Watched)
        {
            local.Watched = true; // reached 95% on another PC
            changed = true;
        }
        if (pending?.Favorite is null && local.Favorite != server.Favorite)
        {
            local.Favorite = server.Favorite;
            changed = true;
        }
        if (changed) StateChanged?.Invoke(fileId);
    }

    // ───────────────────────── Old local resume points ─────────────────────────

    public static bool HasLegacyProgress => File.Exists(LegacyPath);

    /// <summary>
    /// One-time upload of the old local progress.json (feature-roadmap.md,
    /// section 4). Only entries for this user's files are sent, and the
    /// server never lets them overwrite newer data. On success the file is
    /// renamed to progress.imported.json and never read again. If none of
    /// its entries belong to this user it is left alone, since it may belong
    /// to another account or server. Returns how many were imported.
    /// </summary>
    public async Task<int> ImportLegacyAsync(IReadOnlySet<int> fileIds)
    {
        Dictionary<int, WatchProgress>? old;
        try
        {
            old = JsonSerializer.Deserialize<Dictionary<int, WatchProgress>>(await File.ReadAllTextAsync(LegacyPath));
        }
        catch (FileNotFoundException)
        {
            return 0;
        }

        var items = (old ?? [])
            .Where(kv => fileIds.Contains(kv.Key) && kv.Value.PositionMs > 0)
            .Select(kv => new ApiClient.ImportItem(kv.Key, kv.Value.PositionMs, kv.Value.DurationMs,
                DateTime.SpecifyKind(kv.Value.UpdatedAt, DateTimeKind.Utc)))
            .ToList();
        if (items.Count == 0 && old is { Count: > 0 }) return 0;

        var imported = 0;
        foreach (var batch in items.Chunk(ImportBatchSize))
            await WithSessionAsync(async ct => imported += await _api.ImportProgressAsync(batch, ct));

        File.Move(LegacyPath, Path.Combine(AppFolder, "progress.imported.json"), overwrite: true);
        AppLog.Write("sync.log", $"imported {imported} of {items.Count} local resume point(s) to the server");
        return imported;
    }

    // ───────────────────────── Offline queue on disk ─────────────────────────

    private sealed class PendingChange
    {
        public bool HasProgress { get; set; }
        public long PositionMs { get; set; }
        public long DurationMs { get; set; }
        public DateTime ProgressAt { get; set; }
        public DateTime? LastWatchedAt { get; set; }

        public bool? Watched { get; set; }
        public bool? Favorite { get; set; }
        public DateTime FlagsAt { get; set; }

        /// <summary>Bumped on every change, so a send only clears what it actually sent.</summary>
        public int Version { get; set; }

        public PendingChange Copy() => (PendingChange)MemberwiseClone();
    }

    private Dictionary<int, PendingChange> LoadPending()
    {
        try
        {
            if (File.Exists(_pendingPath))
                return JsonSerializer.Deserialize<Dictionary<int, PendingChange>>(File.ReadAllText(_pendingPath)) ?? [];
        }
        catch (Exception ex)
        {
            App.LogToFile("ProgressSync.LoadPending", ex);
        }
        return [];
    }

    private void SavePending()
    {
        try
        {
            if (_pending.Count == 0)
            {
                if (File.Exists(_pendingPath)) File.Delete(_pendingPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
            var tmp = _pendingPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_pending));
            File.Move(tmp, _pendingPath, overwrite: true);
        }
        catch (Exception ex)
        {
            App.LogToFile("ProgressSync.SavePending", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _retryTimer.Stop();
        SavePending();
    }
}
