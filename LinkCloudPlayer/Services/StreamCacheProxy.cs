using System.Diagnostics;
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
    // Below this much read-ahead (after shrinking for a full disk) the cache
    // is pointless; playback falls back to streaming directly.
    private const long MinReadAheadBytes = 32L * 1024 * 1024;
    private const int DiskFullShrinkChunks = 8;
    // Held open (exclusively) for a session's lifetime; see CleanupStale.
    private const string LockFileName = ".session.lock";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    public static readonly string CacheRoot = Path.Combine(Path.GetTempPath(), "LinkCloudPlayer", "stream-cache");

    // Swapped for a fresh one if the login token in it expires (see _renewUrl).
    private volatile string _originUrl;
    private readonly Func<CancellationToken, Task<string?>>? _renewUrl;
    // The file's validators from the first response: a later response that
    // doesn't match means the file was replaced on the server mid-playback.
    private string? _etag;
    private DateTimeOffset? _lastModified;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly string _secret = Guid.NewGuid().ToString("N");
    private TcpListener? _listener;
    private FileStream? _lockFile;
    private int _disposed;
    private string _contentType = "application/octet-stream";
    private int _chunkCount;

    // ── Sizing (guarded by _gate; shrunk if the disk fills up) ──
    private long _cacheCapBytes;
    private int _readAheadChunks;   // high-water mark: download until this far ahead of VLC
    private int _refillChunks;      // low-water gap: once full, resume only after VLC has used this much

    // ── Downloader state (guarded by _gate) ──
    private bool _idle;                          // read-ahead window was full; waiting for the low-water mark
    private CancellationTokenSource? _runCts;    // the download run in progress, so a jump can interrupt it
    private int _runChunk = -1;                  // the chunk that run is fetching
    private bool _runJumped;                     // that run was interrupted because VLC moved elsewhere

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
    private long _newestRequestStart;    // first byte VLC asked for in that request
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

    private StreamCacheProxy(string originUrl, Func<CancellationToken, Task<string?>>? renewUrl)
    {
        _originUrl = originUrl;
        _renewUrl = renewUrl;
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
    /// <param name="renewUrl">
    /// Gets a fresh stream URL (signing in again if needed) when the server
    /// rejects the current one's login token mid-playback; returns null if it can't.
    /// </param>
    public static async Task<StreamCacheProxy> StartAsync(string originUrl,
        Func<CancellationToken, Task<string?>>? renewUrl, CancellationToken ct)
    {
        var proxy = new StreamCacheProxy(originUrl, renewUrl);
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
            _etag = res.Headers.ETag?.Tag;
            _lastModified = res.Content.Headers.LastModified;
        }
        if (Length <= 0) throw new InvalidOperationException("Empty file.");

        // Cache size: up to 4 GB, but never more than a quarter of the free
        // space on the temp drive.
        Directory.CreateDirectory(_dir);
        // Marks this folder as in use, so CleanupStale (in this or another
        // instance of the app) leaves it alone. Deleted when closed.
        _lockFile = new FileStream(Path.Combine(_dir, LockFileName), FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_dir))!).AvailableFreeSpace;
        _cacheCapBytes = Math.Min(MaxCacheBytes, free / 4);
        if (_cacheCapBytes < MinCacheBytes)
            throw new IOException("Not enough free disk space for the stream cache.");
        _readAheadChunks = (int)(Math.Min(MaxReadAheadBytes, _cacheCapBytes / 2) / ChunkSize);
        _refillChunks = Math.Max(1, _readAheadChunks / 8);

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

    /// <summary>
    /// VLC's most recent HTTP request: a counter that changes with every new
    /// request, and the first byte it asked for. After a seek, VLC opens a new
    /// request at the byte where that point in the video starts, which gives
    /// the seek bar an exact time ↔ byte pair.
    /// </summary>
    public (int Id, long Start) NewestRequest
    {
        get { lock (_gate) return (_newestRequestId, _newestRequestStart); }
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
                    _newestRequestStart = start;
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
        using var reader = new ChunkFileReader();
        var pos = start;
        while (pos <= end)
        {
            var want = (int)Math.Min(buffer.Length, end - pos + 1);
            var n = await ReadAsync(client, reader, pos, buffer, want, id, ct);
            if (n <= 0) return; // client went away while waiting
            await stream.WriteAsync(buffer.AsMemory(0, n), ct);
            pos += n;
        }
    }

    // Copies up to `count` bytes at `pos` into `buffer`, waiting for the
    // download to get there if needed. Returns 0 if the client disconnected.
    private async Task<int> ReadAsync(TcpClient client, ChunkFileReader reader, long pos, byte[] buffer, int count, int id, CancellationToken ct)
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
                    var n = reader.Read(file, offset, buffer, count);
                    if (n > 0)
                    {
                        lock (_gate) if (id == _newestRequestId) _stallSince = null;
                        return n;
                    }
                    // Couldn't read it. Either we evicted it in the meantime
                    // (the entry is already gone), or it vanished from disk
                    // underneath us - a temp cleaner, antivirus, a disk error.
                    // In that case forget it so it's downloaded again; looping
                    // on the stale entry would spin a core forever.
                    var vanished = false;
                    lock (_gate)
                    {
                        if (_chunkFiles[chunk] == file)
                        {
                            _chunkFiles[chunk] = null;
                            _cachedCount--;
                            vanished = true;
                            PulseLocked();
                        }
                    }
                    if (vanished) AppLog.Write("stream.log", $"cache chunk {chunk} missing from disk, fetching it again");
                    continue;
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

    // Reads chunk files for one VLC request, keeping the current chunk's file
    // open between reads: a chunk is read in 8 pieces of 256 KB, and opening
    // the file for each one (with antivirus scanning %TEMP% on every open)
    // was needless overhead. Safe because chunk file names are never reused
    // (each has a generation number), so an open file always holds the right
    // data; FileShare.Delete still lets eviction delete it while it's open.
    private sealed class ChunkFileReader : IDisposable
    {
        private string? _path;
        private FileStream? _file;

        // Returns 0 if the file can't be read (evicted, or gone from disk).
        public int Read(string path, int offset, byte[] buffer, int count)
        {
            try
            {
                if (_file is null || _path != path)
                {
                    Close();
                    _file = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
                    _path = path;
                }
                _file.Position = offset;
                return _file.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Close();
                return 0;
            }
        }

        private void Close()
        {
            _file?.Dispose();
            _file = null;
            _path = null;
        }

        public void Dispose() => Close();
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
        if (!moved) return;
        PulseLocked();

        // If the download in progress isn't for the chunk now needed next,
        // interrupt it straight away. Otherwise it would only notice on its
        // next packet - up to StallTimeout on a stalled connection.
        if (_runCts is { } run && _runChunk >= 0 && NextMissingChunkLocked() != _runChunk)
        {
            _runJumped = true;
            _runCts = null;
            // Cancel outside the lock: it runs the socket's callbacks inline.
            ThreadPool.QueueUserWorkItem(static s =>
            {
                try { ((CancellationTokenSource)s!).Cancel(); }
                catch (ObjectDisposedException) { } // the run finished first
            }, run);
        }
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
        var renewedLogin = false; // a fresh URL was already tried for the current rejection
        while (!ct.IsCancellationRequested)
        {
            int next, last = -1;
            Task changed;
            lock (_gate)
            {
                next = NextMissingChunkLocked();
                // Hysteresis: once the read-ahead window has been filled,
                // don't top it up chunk by chunk (a new request per 2 MB of
                // playback) - wait until VLC has used up _refillChunks, then
                // fetch that whole stretch in one request. A gap close to
                // VLC's position (a seek, a lost chunk) still starts at once.
                if (next >= 0 && _idle && next - FocusChunkLocked() > _readAheadChunks - _refillChunks) next = -1;
                _idle = next < 0;
                if (next >= 0) last = RunEndLocked(next);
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
                await DownloadRunAsync(next, last, gotData, ct);
                // Treat the window as full again after every run: the window
                // end moves on while a refill downloads, and topping up those
                // last chunk or two straight away meant a tiny extra request
                // after each refill. Gaps near VLC's position still start at
                // once (the hysteresis check only defers far-ahead ones).
                lock (_gate) _idle = true;
                failures = 0;
                if (gotData.Value) renewedLogin = false;
                SetNetworkState(StreamNetworkState.Ok);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (AuthRejectedException ex)
            {
                // The login token in the URL has most likely expired (e.g.
                // after a long pause). Get a fresh URL once; if the server
                // still refuses, it's a real refusal.
                var url = renewedLogin ? null : await TryRenewUrlAsync(ct);
                if (url is null)
                {
                    GiveUp(ex.Message);
                    break;
                }
                renewedLogin = true;
                _originUrl = url;
                AppLog.Write("stream.log", $"{ex.Message} - signed in again, retrying with a fresh stream URL");
            }
            catch (FatalStreamException ex)
            {
                GiveUp(ex.Message);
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

    private void GiveUp(string message)
    {
        AppLog.Write("stream.log", $"giving up: {message}");
        lock (_gate) _fatalError = message;
        SetNetworkState(StreamNetworkState.Failed);
        Pulse();
    }

    private async Task<string?> TryRenewUrlAsync(CancellationToken ct)
    {
        if (_renewUrl is null) return null;
        try { return await _renewUrl(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            AppLog.Write("stream.log", $"couldn't renew the stream URL: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // One Range request for chunks first..last (a run of missing chunks),
    // downloaded in order until done or until VLC's position jumps somewhere
    // this run isn't useful for (SetFocus then interrupts it).
    private async Task DownloadRunAsync(int first, int last, StrongBox<bool> gotData, CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stats = new RunStats();
        var clock = Stopwatch.StartNew();
        var bytesAtStart = BytesDownloaded;
        int aheadChunks;
        lock (_gate)
        {
            _runCts = runCts;
            _runChunk = first;
            _runJumped = false;
            aheadChunks = CachedAheadChunksLocked();
        }
        try
        {
            await DownloadRunCoreAsync(first, last, runCts, gotData, stats, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && RunJumped())
        {
            // Interrupted by a jump: not an error. The fetch loop starts
            // over from VLC's new position right away.
            lock (_gate) _liveChunk = -1;
            stats.End = "interrupted (VLC jumped elsewhere)";
        }
        finally
        {
            lock (_gate)
            {
                if (_runCts == runCts) _runCts = null;
                _runChunk = -1;
            }
            LogRun(first, last, aheadChunks, stats, BytesDownloaded - bytesAtStart, clock.Elapsed,
                stats.End ?? (ct.IsCancellationRequested ? "cancelled (player closed)" : "failed (see next line)"));
        }
    }

    // One line per download run, so the read-ahead behaviour can be checked
    // from stream.log: once the window is full, a run should start only about
    // every _refillChunks of playback and fetch about that much.
    private void LogRun(int first, int last, int aheadChunks, RunStats stats, long bytes, TimeSpan elapsed, string end)
    {
        var seconds = Math.Max(elapsed.TotalSeconds, 0.001);
        AppLog.Write("stream.log",
            $"download chunks {first}-{last} ({FormatBytes((long)(last - first + 1) * ChunkSize)} asked, " +
            $"at {FormatBytes((long)first * ChunkSize)} of {FormatBytes(Length)}, " +
            $"{FormatBytes((long)aheadChunks * ChunkSize)} already buffered ahead): " +
            $"saved {stats.ChunksDone} chunks, received {FormatBytes(bytes)} in {seconds:0.0}s " +
            $"({FormatBytes((long)(bytes / seconds))}/s) - {end}");
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    // Chunks cached contiguously from VLC's position onwards.
    private int CachedAheadChunksLocked()
    {
        var count = 0;
        for (var i = FocusChunkLocked(); i < _chunkCount && _chunkFiles[i] is not null; i++) count++;
        return count;
    }

    private sealed class RunStats
    {
        public int ChunksDone;
        public string? End; // why the run ended; null = it threw
    }

    private bool RunJumped()
    {
        lock (_gate) return _runJumped;
    }

    private async Task DownloadRunCoreAsync(int first, int last, CancellationTokenSource runCts, StrongBox<bool> gotData,
        RunStats stats, CancellationToken ct)
    {
        runCts.CancelAfter(StallTimeout);

        // A bounded range: when the run completes, the response has been read
        // to its end, so the connection goes back to the pool for the next run
        // (an open-ended one would have to be torn down and re-established).
        using var req = new HttpRequestMessage(HttpMethod.Get, _originUrl)
        {
            // HTTP/2 if the server offers it: abandoning a run after a seek
            // then resets one stream rather than dropping the connection.
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        req.Headers.Range = new RangeHeaderValue((long)first * ChunkSize,
            Math.Min(Length, (long)(last + 1) * ChunkSize) - 1);
        using var res = await SendWithStallCheck(req, runCts.Token, ct);

        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new AuthRejectedException($"Server refused the stream ({(int)res.StatusCode})");
        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new FatalStreamException($"Server refused the stream ({(int)res.StatusCode}).");
        if (res.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"Unexpected status {(int)res.StatusCode}.");
        if (res.Content.Headers.ContentRange?.From is long from && from != (long)first * ChunkSize)
            throw new HttpRequestException($"Server returned range starting at {from}, asked for {(long)first * ChunkSize}.");
        EnsureSameFile(res);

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
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !RunJumped())
                {
                    throw new TimeoutException($"No data from the server for {StallTimeout.TotalSeconds:0}s.");
                }
                if (n == 0) throw new IOException("Server closed the connection early.");

                filled += n;
                if (!gotData.Value)
                {
                    gotData.Value = true;
                    // Data is flowing again: clear "reconnecting" now, not
                    // when this (possibly minutes-long) run finishes.
                    SetNetworkState(StreamNetworkState.Ok);
                }
                Interlocked.Add(ref _bytesDownloaded, n);
                bool abandon;
                lock (_gate)
                {
                    _liveFilled = filled;
                    abandon = NextMissingChunkLocked() != chunk; // VLC jumped elsewhere
                    if (abandon) _liveChunk = -1;
                }
                Pulse();
                if (abandon)
                {
                    stats.End = "abandoned mid-chunk (VLC moved elsewhere)";
                    return;
                }
            }

            // All of this chunk is in memory (readable as the live chunk), so
            // the run is now effectively on the next one. Without this, VLC
            // reading on into the next chunk while this one is still being
            // written to disk looked like a jump away from the run, which
            // interrupted it - a new request for every 2 MB while playback
            // was catching up with the download (at start and after seeks).
            if (chunk < last) lock (_gate) _runChunk = chunk + 1;

            Directory.CreateDirectory(_dir); // in case a cleanup elsewhere removed it
            var path = Path.Combine(_dir, $"{chunk}_{Interlocked.Increment(ref _fileGeneration)}.bin");
            try
            {
                await using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous);
                await fs.WriteAsync(_liveBuffer.AsMemory(0, length), ct);
            }
            catch (IOException ex) when (IsDiskFull(ex))
            {
                TryDeleteFile(path);
                ShrinkForFullDisk(); // throws FatalStreamException if too little room is left
                stats.End = "disk full, cache shrunk";
                return;              // the fetch loop retries with the smaller cache
            }

            bool keepGoing;
            var evicted = new List<string>();
            lock (_gate)
            {
                _chunkFiles[chunk] = path;
                _cachedCount++;
                _lastUse[chunk] = ++_useClock;
                _liveChunk = -1;
                EvictLocked(evicted);
                keepGoing = chunk < last && NextMissingChunkLocked() == chunk + 1;
                if (keepGoing) _runChunk = chunk + 1;
            }
            stats.ChunksDone++;
            DeleteFiles(evicted);
            Pulse();
            if (!keepGoing)
            {
                stats.End = chunk == last ? "complete" : "stopped early (VLC moved elsewhere)";
                return;
            }
            chunk++;
        }
    }

    private async Task<HttpResponseMessage> SendWithStallCheck(HttpRequestMessage req, CancellationToken runToken, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, runToken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !RunJumped())
        {
            throw new TimeoutException($"Server didn't respond within {StallTimeout.TotalSeconds:0}s.");
        }
    }

    // Bytes from a replaced file mixed into the cache would play as garbage,
    // so stop if the file no longer matches what the first response described.
    // (PlayerView then reopens it, streaming directly.)
    private void EnsureSameFile(HttpResponseMessage res)
    {
        var changed =
            (_etag is not null && res.Headers.ETag?.Tag is { } etag && etag != _etag)
            || (_lastModified is { } before && res.Content.Headers.LastModified is { } now && now != before)
            || (res.Content.Headers.ContentRange?.Length is long length && length != Length);
        if (changed) throw new FatalStreamException("The file was changed on the server during playback.");
    }

    private int FocusChunkLocked() => (int)(_focusOffset / ChunkSize);

    // Last chunk of the run of missing chunks starting at `first`, within the
    // read-ahead window (so one request covers exactly what's needed).
    private int RunEndLocked(int first)
    {
        var windowEnd = Math.Min(_chunkCount - 1, FocusChunkLocked() + _readAheadChunks);
        var end = first;
        while (end < windowEnd && _chunkFiles[end + 1] is null) end++;
        return end;
    }

    private static bool IsDiskFull(IOException ex) =>
        ex.HResult is unchecked((int)0x80070070)   // ERROR_DISK_FULL
                   or unchecked((int)0x80070027);  // ERROR_HANDLE_DISK_FULL

    // The disk filled up (something else used the space since the cache cap
    // was worked out at start). Shrink the cache to below what it holds now
    // and evict, so the next write has room; give up - and let playback fall
    // back to streaming directly - once the read-ahead would be too small to
    // be worth it. Each call shrinks the read-ahead, so this always ends.
    private void ShrinkForFullDisk()
    {
        var evicted = new List<string>();
        long cap;
        int readAhead;
        lock (_gate)
        {
            _cacheCapBytes = Math.Max(0, (long)(_cachedCount - DiskFullShrinkChunks) * ChunkSize);
            _readAheadChunks = (int)Math.Max(0, Math.Min(_readAheadChunks - DiskFullShrinkChunks, _cacheCapBytes / 2 / ChunkSize));
            _refillChunks = Math.Max(1, _readAheadChunks / 8);
            cap = _cacheCapBytes;
            readAhead = _readAheadChunks;
            EvictLocked(evicted);
        }
        DeleteFiles(evicted);
        AppLog.Write("stream.log", $"disk full: cache shrunk to {cap / (1024 * 1024)} MB, read-ahead {(long)readAhead * ChunkSize / (1024 * 1024)} MB");
        if ((long)readAhead * ChunkSize < MinReadAheadBytes)
            throw new FatalStreamException("Not enough free disk space left for the stream cache.");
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
    // VLC's position until the cache is back under its cap. Only collects the
    // files: the caller deletes them after releasing _gate, so a slow delete
    // (antivirus) never holds up readers or the UI thread's GetCachedRanges.
    private void EvictLocked(List<string> toDelete)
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
            toDelete.Add(path);
        }
    }

    private static void DeleteFiles(List<string> paths)
    {
        foreach (var path in paths) TryDeleteFile(path);
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch { /* a reader still has it open (FileShare.Delete) - removed when it closes */ }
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

    // Called from the UI thread (closing the player), so all the work happens
    // on the thread pool: cancelling runs the network code's callbacks
    // inline, and deleting the cache means deleting up to ~2000 chunk files -
    // either would freeze the UI for a moment if done here.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            _cts.Cancel();
            try { _listener?.Stop(); } catch { }
            Pulse();
            _http.Dispose();
            _lockFile?.Dispose();
            // Retried while in-flight reads/writes notice the cancellation.
            // Anything still left (app exited first) is removed by
            // CleanupStale on the next launch.
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (TryDeleteDir(_dir)) return;
                await Task.Delay(500);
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
                if (IsLiveSession(dir)) continue;
                try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
            }
        }
        catch { /* best-effort */ }
    }

    // A running session (in this or another instance of the app) holds its
    // lock file open exclusively. Without this check, starting a second
    // instance deleted the first one's chunk files mid-playback.
    private static bool IsLiveSession(string dir)
    {
        try
        {
            using (new FileStream(Path.Combine(dir, LockFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return false; // nobody holds it: that session ended without cleaning up
        }
        catch (FileNotFoundException)
        {
            // No lock file: a session that's starting this very moment (folder
            // created, lock not yet), or one from an older build. Only the
            // latter can be old.
            try { return DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) < TimeSpan.FromMinutes(2); }
            catch { return true; }
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }                 // sharing violation: held open by a live session
        catch (UnauthorizedAccessException) { return true; } // being deleted, or not ours to touch
    }

    private sealed class FatalStreamException(string message) : Exception(message);

    // 401/403: probably an expired login token - worth one retry with a fresh URL.
    private sealed class AuthRejectedException(string message) : Exception(message);

    private sealed class StrongBox<T> { public T? Value; }
}
