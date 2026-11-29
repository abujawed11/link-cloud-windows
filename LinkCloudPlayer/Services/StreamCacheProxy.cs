using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace LinkCloudPlayer.Services;

public enum StreamNetworkState { Ok, Reconnecting, Failed }

/// <summary>
/// A tiny local HTTP server that sits between LibVLC and the link-cloud
/// server: VLC plays <see cref="Url"/> (127.0.0.1), and this class fetches
/// the real file from the server with Range requests, keeping what it has
/// downloaded in a disk cache.
///
/// What this buys over VLC streaming the server URL directly:
///  - Big read-ahead: up to 512 MB is downloaded ahead of the playback
///    position (VLC's own prefetch is a 16 MB in-memory window), so slow or
///    bursty connections build up a real cushion.
///  - Seeking inside data that was already downloaded (backwards, or forward
///    within the read-ahead) is served from disk instantly - no new request.
///  - Network drops are retried here, below VLC, with backoff. VLC just sees
///    a slow stream instead of an error, and playback carries on once the
///    connection is back.
///  - Exact knowledge of which byte ranges are cached, for the seek bar.
///
/// The file is cached as fixed-size chunk files in a per-session temp folder,
/// capped in size (least-recently-used chunks outside the read-ahead window
/// are evicted), and deleted when playback ends.
/// </summary>
public sealed class StreamCacheProxy : IDisposable
{
    private const int ChunkSize = 2 * 1024 * 1024;
    private const long MaxCacheBytes = 4L * 1024 * 1024 * 1024;
    private const long MinCacheBytes = 256L * 1024 * 1024;
    private const long MaxReadAheadBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    public static readonly string CacheRoot = Path.Combine(Path.GetTempPath(), "LinkCloudPlayer", "stream-cache");

    private readonly string _originUrl;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly string _secret = Guid.NewGuid().ToString("N");
    private TcpListener? _listener;
    private string _contentType = "application/octet-stream";
    private long _cacheCapBytes;
    private int _readAheadChunks;
    private int _chunkCount;

    // ── Chunk state (all guarded by _gate) ──
    private string?[] _chunkFiles = [];  // path of a fully downloaded chunk, null = not cached
    private long[] _lastUse = [];        // LRU stamps for eviction
    private long _useClock;
    private int _cachedCount;
    private long _fileGeneration;

    // The chunk currently being downloaded, readable before it's complete
    // so a reader never has to wait for a whole chunk after a seek.
    private int _liveChunk = -1;
    private readonly byte[] _liveBuffer = new byte[ChunkSize];
    private int _liveFilled;

    // Where VLC is reading - the download follows this.
    private long _focusOffset;
    private int _newestRequestId;
    private DateTime? _stallSince;       // newest reader waiting for data since
    private string? _fatalError;
    private long _bytesDownloaded;

    private TaskCompletionSource _changed = NewSignal();

    public long Length { get; private set; }
    public string Url { get; private set; } = "";
    public StreamNetworkState NetworkState { get; private set; } = StreamNetworkState.Ok;
    public bool IsFailed => NetworkState == StreamNetworkState.Failed;
    /// <summary>Total bytes received from the server (for a download-speed readout).</summary>
    public long BytesDownloaded => Interlocked.Read(ref _bytesDownloaded);

    /// <summary>How long VLC's current request has been waiting for data, or null if it isn't.</summary>
    public TimeSpan? CurrentStall
    {
        get { lock (_gate) return _stallSince is DateTime t ? DateTime.UtcNow - t : null; }
    }

    private StreamCacheProxy(string originUrl)
    {
        _originUrl = originUrl;
        _dir = Path.Combine(CacheRoot, Guid.NewGuid().ToString("N"));
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // streaming; stalls are detected per read instead
        };
    }

    /// <summary>
    /// Probes the server (size, type, Range support) and starts the local server.
    /// Throws if the file can't be proxied - the caller should then stream directly.
    /// </summary>
    public static async Task<StreamCacheProxy> StartAsync(string originUrl, CancellationToken ct)
    {
        var proxy = new StreamCacheProxy(originUrl);
        try
        {
            await proxy.InitAsync(ct);
            return proxy;
        }
        catch
        {
            proxy.Dispose();
            throw;
        }
    }

    private async Task InitAsync(CancellationToken ct)
    {
        using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token))
        {
            probeCts.CancelAfter(ProbeTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, _originUrl);
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
            if (res.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidOperationException($"Server didn't answer a Range request with 206 (got {(int)res.StatusCode}).");
            Length = res.Content.Headers.ContentRange?.Length
                     ?? throw new InvalidOperationException("Server didn't report the file size.");
            if (res.Content.Headers.ContentType is { } type) _contentType = type.ToString();
        }
        if (Length <= 0) throw new InvalidOperationException("Empty file.");

        // Cache size: up to 4 GB, but never more than a quarter of the free
        // space on the temp drive.
        Directory.CreateDirectory(_dir);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_dir))!).AvailableFreeSpace;
        _cacheCapBytes = Math.Min(MaxCacheBytes, free / 4);
        if (_cacheCapBytes < MinCacheBytes)
            throw new IOException("Not enough free disk space for the stream cache.");
        _readAheadChunks = (int)(Math.Min(MaxReadAheadBytes, _cacheCapBytes / 2) / ChunkSize);

        _chunkCount = (int)((Length + ChunkSize - 1) / ChunkSize);
        _chunkFiles = new string?[_chunkCount];
        _lastUse = new long[_chunkCount];

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"http://127.0.0.1:{port}/{_secret}";

        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(FetchLoopAsync);
    }

    /// <summary>Cached byte ranges, as fractions (0-1) of the file.</summary>
    public List<(double Start, double End)> GetCachedRanges()
    {
        var ranges = new List<(double, double)>();
        lock (_gate)
        {
            long runStart = -1, runEnd = -1;
            for (var i = 0; i < _chunkCount; i++)
            {
                long s = (long)i * ChunkSize, e;
                if (_chunkFiles[i] is not null) e = s + ChunkLength(i);
                else if (i == _liveChunk && _liveFilled > 0) e = s + _liveFilled;
                else continue;

                if (runStart >= 0 && s == runEnd) runEnd = e;
                else
                {
                    if (runStart >= 0) ranges.Add(((double)runStart / Length, (double)runEnd / Length));
                    runStart = s;
                    runEnd = e;
                }
            }
            if (runStart >= 0) ranges.Add(((double)runStart / Length, (double)runEnd / Length));
        }
        return ranges;
    }

    // ───────────────────────── Local HTTP server (VLC side) ─────────────────────────

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        var ct = _cts.Token;
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var head = await ReadRequestHeadAsync(stream, ct);
                if (head is null) return;
                var (method, path, rangeHeader) = head.Value;

                if (path != "/" + _secret)
                {
                    await WriteHeadAsync(stream, "404 Not Found", ["Content-Length: 0"], ct);
                    return;
                }
                if (method is not ("GET" or "HEAD"))
                {
                    await WriteHeadAsync(stream, "405 Method Not Allowed", ["Content-Length: 0"], ct);
                    return;
                }

                long start = 0, end = Length - 1;
                var partial = false;
                if (rangeHeader is not null)
                {
                    if (!TryParseRange(rangeHeader, Length, out start, out end))
                    {
                        await WriteHeadAsync(stream, "416 Range Not Satisfiable",
                            [$"Content-Range: bytes */{Length}", "Content-Length: 0"], ct);
                        return;
                    }
                    partial = true;
                }

                var headers = new List<string>
                {
                    $"Content-Type: {_contentType}",
                    "Accept-Ranges: bytes",
                    $"Content-Length: {end - start + 1}",
                };
                if (partial) headers.Add($"Content-Range: bytes {start}-{end}/{Length}");
                await WriteHeadAsync(stream, partial ? "206 Partial Content" : "200 OK", headers, ct);
                if (method == "HEAD") return;

                int id;
                lock (_gate)
                {
                    id = ++_newestRequestId;
                    _stallSince = null; // a new request supersedes whatever was waiting
                }
                await ServeRangeAsync(client, stream, start, end, id, ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // VLC closed the connection (seek/stop), or we're shutting down.
            }
            catch (Exception ex)
            {
                AppLog.Write("stream.log", $"proxy client error: {ex}");
            }
        }
    }

    private async Task ServeRangeAsync(TcpClient client, NetworkStream stream, long start, long end, int id, CancellationToken ct)
    {
        var buffer = new byte[256 * 1024];
        var pos = start;
        while (pos <= end)
        {
            var want = (int)Math.Min(buffer.Length, end - pos + 1);
            var n = await ReadAsync(client, pos, buffer, want, id, ct);
            if (n <= 0) return; // client went away while waiting
            await stream.WriteAsync(buffer.AsMemory(0, n), ct);
            pos += n;
        }
    }

    // Copies up to `count` bytes at `pos` into `buffer`, waiting for the
    // download to get there if needed. Returns 0 if the client disconnected.
    private async Task<int> ReadAsync(TcpClient client, long pos, byte[] buffer, int count, int id, CancellationToken ct)
    {
        var chunk = (int)(pos / ChunkSize);
        var offset = (int)(pos - (long)chunk * ChunkSize);
        count = Math.Min(count, ChunkLength(chunk) - offset);
        var waiting = false;

        try
        {
            while (true)
            {
                string? file;
                Task changed;
                lock (_gate)
                {
                    if (_fatalError is not null) throw new IOException(_fatalError);
                    var newest = id == _newestRequestId;
                    if (newest) SetFocus(pos);

                    file = _chunkFiles[chunk];
                    if (file is not null)
                    {
                        _lastUse[chunk] = ++_useClock;
                    }
                    else if (_liveChunk == chunk && _liveFilled > offset)
                    {
                        var n = Math.Min(count, _liveFilled - offset);
                        Buffer.BlockCopy(_liveBuffer, offset, buffer, 0, n);
                        if (newest) _stallSince = null;
                        return n;
                    }
                    else
                    {
                        if (!waiting)
                        {
                            waiting = true;
                            SetFocus(pos); // even an older request gets the download pointed at it
                        }
                        if (newest) _stallSince ??= DateTime.UtcNow;
                    }
                    changed = _changed.Task;
                }

                if (file is not null)
                {
                    var n = TryReadFile(file, offset, buffer, count);
                    if (n > 0)
                    {
                        lock (_gate) if (id == _newestRequestId) _stallSince = null;
                        return n;
                    }
                    continue; // evicted in the meantime - go round again
                }

                try { await changed.WaitAsync(TimeSpan.FromSeconds(1), ct); }
                catch (TimeoutException)
                {
                    if (!IsConnected(client)) return 0;
                }
            }
        }
        finally
        {
            if (waiting) lock (_gate) if (id == _newestRequestId) _stallSince = null;
        }
    }

    private static int TryReadFile(string path, int offset, byte[] buffer, int count)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            fs.Seek(offset, SeekOrigin.Begin);
            return fs.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private static bool IsConnected(TcpClient client)
    {
        try
        {
            var socket = client.Client;
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch { return false; }
    }

    // Caller holds _gate.
    private void SetFocus(long pos)
    {
        var moved = pos / ChunkSize != _focusOffset / ChunkSize;
        _focusOffset = pos;
        if (moved) PulseLocked();
    }

    private static async Task<(string Method, string Path, string? Range)?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var filled = 0;
        while (true)
        {
            if (filled == buffer.Length) return null; // headers too large
            var n = await stream.ReadAsync(buffer.AsMemory(filled), ct);
            if (n == 0) return null;
            filled += n;
            var text = Encoding.ASCII.GetString(buffer, 0, filled);
            var endOfHead = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (endOfHead < 0) continue;

            var lines = text[..endOfHead].Split("\r\n");
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2) return null;
            string? range = null;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Trim().Equals("Range", StringComparison.OrdinalIgnoreCase))
                    range = line[(colon + 1)..].Trim();
            }
            var path = requestLine[1];
            var query = path.IndexOf('?');
            if (query >= 0) path = path[..query];
            return (requestLine[0].ToUpperInvariant(), path, range);
        }
    }

    // "bytes=a-b", "bytes=a-" or "bytes=-n" (first range only; VLC never asks for more).
    private static bool TryParseRange(string header, long length, out long start, out long end)
    {
        start = 0;
        end = length - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var spec = header[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return false;
        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();

        if (a.Length == 0)
        {
            if (!long.TryParse(b, out var suffix) || suffix <= 0) return false;
            start = Math.Max(0, length - suffix);
            return true;
        }
        if (!long.TryParse(a, out start) || start < 0 || start >= length) return false;
        if (b.Length > 0)
        {
            if (!long.TryParse(b, out end) || end < start) return false;
            end = Math.Min(end, length - 1); // past-the-end is clamped, per RFC 9110
        }
        return true;
    }

    private static async Task WriteHeadAsync(NetworkStream stream, string status, IEnumerable<string> headers, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        foreach (var h in headers) sb.Append(h).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
    }

    // ───────────────────────── Downloader (server side) ─────────────────────────

    private async Task FetchLoopAsync()
    {
        var ct = _cts.Token;
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            int next;
            Task changed;
            lock (_gate)
            {
                next = NextMissingChunkLocked();
                changed = _changed.Task;
            }
            if (next < 0)
            {
                // Read-ahead window is full; wait until VLC moves on.
                try { await changed.WaitAsync(TimeSpan.FromSeconds(2), ct); }
                catch (TimeoutException) { }
                catch (OperationCanceledException) { break; }
                continue;
            }

            var gotData = new StrongBox<bool>();
            try
            {
                await DownloadRunAsync(next, gotData, ct);
                failures = 0;
                SetNetworkState(StreamNetworkState.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (FatalStreamException ex)
            {
                AppLog.Write("stream.log", $"giving up: {ex.Message}");
                lock (_gate) _fatalError = ex.Message;
                SetNetworkState(StreamNetworkState.Failed);
                Pulse();
                break;
            }
            catch (Exception ex)
            {
                failures = gotData.Value ? 1 : failures + 1;
                SetNetworkState(StreamNetworkState.Reconnecting);
                AppLog.Write("stream.log", $"download error (attempt {failures}): {ex.GetType().Name}: {ex.Message}");
                var delay = TimeSpan.FromSeconds(Math.Min(10, Math.Pow(2, failures - 1)));
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    // One Range request from `first` onwards, downloading chunks in order
    // until the read-ahead window is full, an already-cached chunk is
    // reached, or VLC's position jumps somewhere this run isn't useful for.
    private async Task DownloadRunAsync(int first, StrongBox<bool> gotData, CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        runCts.CancelAfter(StallTimeout);

        using var req = new HttpRequestMessage(HttpMethod.Get, _originUrl);
        req.Headers.Range = new RangeHeaderValue((long)first * ChunkSize, null);
        using var res = await SendWithStallCheck(req, runCts.Token, ct);

        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FatalStreamException($"Server refused the stream ({(int)res.StatusCode}).");
        if (res.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"Unexpected status {(int)res.StatusCode}.");
        if (res.Content.Headers.ContentRange?.From is long from && from != (long)first * ChunkSize)
            throw new HttpRequestException($"Server returned range starting at {from}, asked for {(long)first * ChunkSize}.");

        await using var body = await res.Content.ReadAsStreamAsync(ct);
        var chunk = first;
        while (true)
        {
            var length = ChunkLength(chunk);
            lock (_gate)
            {
                _liveChunk = chunk;
                _liveFilled = 0;
            }

            var filled = 0;
            while (filled < length)
            {
                runCts.CancelAfter(StallTimeout);
                int n;
                try
                {
                    n = await body.ReadAsync(_liveBuffer.AsMemory(filled, length - filled), runCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"No data from the server for {StallTimeout.TotalSeconds:0}s.");
                }
                if (n == 0) throw new IOException("Server closed the connection early.");

                filled += n;
                gotData.Value = true;
                Interlocked.Add(ref _bytesDownloaded, n);
                bool abandon;
                lock (_gate)
                {
                    _liveFilled = filled;
                    abandon = NextMissingChunkLocked() != chunk; // VLC jumped elsewhere
                    if (abandon) _liveChunk = -1;
                }
                Pulse();
                if (abandon) return;
            }

            Directory.CreateDirectory(_dir); // in case a cleanup elsewhere removed it
            var path = Path.Combine(_dir, $"{chunk}_{Interlocked.Increment(ref _fileGeneration)}.bin");
            await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous))
                await fs.WriteAsync(_liveBuffer.AsMemory(0, length), ct);

            bool keepGoing;
            lock (_gate)
            {
                _chunkFiles[chunk] = path;
                _cachedCount++;
                _lastUse[chunk] = ++_useClock;
                _liveChunk = -1;
                EvictLocked();
                keepGoing = NextMissingChunkLocked() == chunk + 1;
            }
            Pulse();
            if (!keepGoing) return;
            chunk++;
        }
    }

    private async Task<HttpResponseMessage> SendWithStallCheck(HttpRequestMessage req, CancellationToken runToken, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, runToken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Server didn't respond within {StallTimeout.TotalSeconds:0}s.");
        }
    }

    // First chunk not yet cached from VLC's position to the end of the read-ahead window, or -1.
    private int NextMissingChunkLocked()
    {
        var focus = (int)(_focusOffset / ChunkSize);
        var last = Math.Min(_chunkCount - 1, focus + _readAheadChunks);
        for (var i = focus; i <= last; i++)
            if (_chunkFiles[i] is null) return i;
        return -1;
    }

    // Drops least-recently-used chunks outside the protected window around
    // VLC's position until the cache is back under its cap.
    private void EvictLocked()
    {
        var focus = (int)(_focusOffset / ChunkSize);
        int protectFrom = focus - 2, protectTo = focus + _readAheadChunks;
        while ((long)_cachedCount * ChunkSize > _cacheCapBytes)
        {
            var victim = -1;
            var oldest = long.MaxValue;
            for (var i = 0; i < _chunkCount; i++)
            {
                if (_chunkFiles[i] is null || (i >= protectFrom && i <= protectTo)) continue;
                if (_lastUse[i] < oldest) { oldest = _lastUse[i]; victim = i; }
            }
            if (victim < 0) return;
            var path = _chunkFiles[victim]!;
            _chunkFiles[victim] = null;
            _cachedCount--;
            try { File.Delete(path); } catch { /* reader still has it open - removed when it closes */ }
        }
    }

    private int ChunkLength(int chunk) =>
        (int)Math.Min(ChunkSize, Length - (long)chunk * ChunkSize);

    private void SetNetworkState(StreamNetworkState state)
    {
        if (NetworkState == StreamNetworkState.Failed) return;
        NetworkState = state;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Pulse()
    {
        lock (_gate) PulseLocked();
    }

    private void PulseLocked()
    {
        var old = _changed;
        _changed = NewSignal();
        old.TrySetResult();
    }

    // ───────────────────────── Cleanup ─────────────────────────

    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        Pulse();
        _http.Dispose();
        // Right away (VLC is already stopped, so usually nothing is open)...
        if (TryDeleteDir(_dir)) return;
        // ...otherwise once in-flight reads/writes have noticed the cancellation.
        // Anything still left (app exited first) is removed by CleanupStale on the next launch.
        var dir = _dir;
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(500);
                if (TryDeleteDir(dir)) return;
            }
        });
    }

    private static bool TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Removes cache folders left behind by a previous run that crashed or was killed.</summary>
    public static void CleanupStale()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            foreach (var dir in Directory.GetDirectories(CacheRoot))
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* in use by another instance */ }
            }
        }
        catch { /* best-effort */ }
    }

    private sealed class FatalStreamException(string message) : Exception(message);

    private sealed class StrongBox<T> { public T? Value; }
}
