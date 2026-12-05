using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Live updates from the server (SSE_PLAN.md section 6.1 in the link-cloud
/// repo): one long-lived GET /api/jobs/events, read line by line as
/// Server-Sent Events. Raises <see cref="LibraryChanged"/> when the file list
/// changes on another device, and <see cref="StoryboardChanged"/> for
/// seek-preview progress.
///
/// Reliability:
///  - a watchdog drops the connection when nothing (not even the server's
///    25 s ping) arrives for 60 s, which catches dead sockets after sleep or a
///    Wi-Fi change that never raise an error;
///  - it reconnects with backoff (the server's retry, doubling up to 60 s,
///    reset once a connection has lasted a minute);
///  - on 401 it renews the session once; if that fails it stops, and the
///    normal login flow takes over on the next API call;
///  - events sent while disconnected are lost, so <see cref="Connected"/>
///    says whether this is a reconnect, and the library catches up then.
///
/// Every event is raised on the UI thread. Dispose to stop.
/// </summary>
public sealed class LiveEvents : IDisposable
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new();

    private readonly ApiClient _api;
    private readonly Func<Task<bool>> _renewSession;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private TimeSpan _retry = TimeSpan.FromSeconds(3); // the server's `retry:` overrides this
    private bool _everConnected;

    /// <summary>The file list changed (another device, a finished download or upload, or this app's own action).</summary>
    public event Action<LibraryEvent>? LibraryChanged;

    /// <summary>A seek-bar preview's status changed.</summary>
    public event Action<StoryboardStatusItem>? StoryboardChanged;

    /// <summary>The stream is live. True = a reconnect: events may have been missed meanwhile.</summary>
    public event Action<bool>? Connected;

    public event Action? Disconnected;

    public bool IsConnected { get; private set; }

    /// <summary>When the stream last went down (null while connected or before the first try).</summary>
    public DateTime? DownSinceUtc { get; private set; }

    public LiveEvents(ApiClient api, Func<Task<bool>> renewSession)
    {
        _api = api;
        _renewSession = renewSession;
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        var renewedOnce = false;
        while (!ct.IsCancellationRequested)
        {
            if (backoff > TimeSpan.Zero)
            {
                try { await Task.Delay(backoff, ct); }
                catch (OperationCanceledException) { return; }
            }

            var started = DateTime.UtcNow;
            string reason;
            try
            {
                using var res = await _api.OpenEventStreamAsync(ct);
                renewedOnce = false;
                await ReadAsync(res, ct);
                reason = "server closed the stream";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                SetDisconnected();
                if (renewedOnce || !await _renewSession())
                {
                    Log("stopped: session expired and could not be renewed");
                    return;
                }
                renewedOnce = true;
                Log("session renewed, reconnecting");
                backoff = TimeSpan.Zero;
                continue;
            }
            catch (WatchdogException)
            {
                reason = $"nothing received for {Watchdog.TotalSeconds:0} s";
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }

            SetDisconnected();
            // A connection that held for a while was healthy: start the backoff over.
            backoff = DateTime.UtcNow - started >= StableAfter || backoff == TimeSpan.Zero
                ? _retry
                : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            Log($"disconnected ({reason}); retrying in {backoff.TotalSeconds:0.#} s");
        }
    }

    // Standard SSE parsing: "event:" / "data:" lines, a blank line ends an
    // event, ":" lines are comments (the server's pings), "retry:" sets the
    // reconnect delay.
    private async Task ReadAsync(HttpResponseMessage res, CancellationToken ct)
    {
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(body, Encoding.UTF8);
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);

        string? eventName = null;
        var data = new StringBuilder();
        while (true)
        {
            watchdog.CancelAfter(Watchdog);
            string? line;
            try
            {
                line = await reader.ReadLineAsync(watchdog.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new WatchdogException();
            }
            if (line is null) return; // the server ended the response

            if (line.Length == 0)
            {
                if (data.Length > 0) Dispatch(eventName ?? "message", data.ToString());
                eventName = null;
                data.Clear();
                continue;
            }
            if (line[0] == ':') continue;

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (field)
            {
                case "event":
                    eventName = value;
                    break;
                case "data":
                    if (data.Length > 0) data.Append('\n');
                    data.Append(value);
                    break;
                case "retry":
                    if (int.TryParse(value, out var ms) && ms > 0) _retry = TimeSpan.FromMilliseconds(ms);
                    break;
            }
        }
    }

    private void Dispatch(string name, string data)
    {
        try
        {
            switch (name)
            {
                case "hello":
                    var reconnect = _everConnected;
                    _everConnected = true;
                    Log(reconnect ? "reconnected" : "connected");
                    OnUi(() =>
                    {
                        IsConnected = true;
                        DownSinceUtc = null;
                        Connected?.Invoke(reconnect);
                    });
                    break;
                case "library":
                    var ev = JsonSerializer.Deserialize<LibraryEvent>(data, Json);
                    if (ev is not null && ev.FileIds.Count > 0) OnUi(() => LibraryChanged?.Invoke(ev));
                    break;
                case "storyboard":
                    var sb = JsonSerializer.Deserialize<StoryboardEventData>(data, Json);
                    if (sb is not null && sb.FileId > 0)
                    {
                        var item = new StoryboardStatusItem
                        {
                            Id = sb.FileId, Status = sb.Status ?? "none", Progress = sb.Progress ?? 0, Error = sb.Error,
                        };
                        OnUi(() => StoryboardChanged?.Invoke(item));
                    }
                    break;
                // progress (download jobs), r2 and media-info: not used by this app yet.
            }
        }
        catch (JsonException ex)
        {
            Log($"ignored a malformed '{name}' event: {ex.Message}");
        }
    }

    private void SetDisconnected()
    {
        OnUi(() =>
        {
            DownSinceUtc ??= DateTime.UtcNow;
            if (!IsConnected) return;
            IsConnected = false;
            Disconnected?.Invoke();
        });
    }

    private void OnUi(Action action)
    {
        if (_cts.IsCancellationRequested) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_cts.IsCancellationRequested) return;
            try { action(); }
            catch (Exception ex) { App.LogToFile("LiveEvents: handler", ex); }
        });
    }

    private static void Log(string message) => AppLog.Write("live.log", message);

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel(); // aborts the open request and the read
        Log("stopped");
    }

    private sealed class WatchdogException : Exception;

    // The server's storyboard snapshot: { file_id, user_id, status, progress, error }.
    private sealed class StoryboardEventData
    {
        [JsonPropertyName("file_id")] public int FileId { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("progress")] public int? Progress { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
    }
}
