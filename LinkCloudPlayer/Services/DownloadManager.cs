using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Threading;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

public enum DownloadStatus { Queued, Downloading, Reconnecting, Completed, Failed, Cancelled }

/// <summary>One "Download to PC". All properties change on the UI thread.</summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    internal DownloadItem(FileItem file, string targetPath)
    {
        File = file;
        TargetPath = targetPath;
        Total = file.SizeBytes > 0 ? file.SizeBytes : null;
    }

    public FileItem File { get; }
    public string TargetPath { get; }
    /// <summary>
    /// Partial data while downloading; renamed to TargetPath when complete.
    /// Includes the file id, so leftovers of a different file with the same
    /// name are never continued.
    /// </summary>
    public string PartPath => $"{TargetPath}.{File.Id}.lcpart";
    public string FileName => Path.GetFileName(TargetPath);

    public DownloadStatus Status { get; private set; } = DownloadStatus.Queued;
    public long Received { get; private set; }
    public long? Total { get; private set; }
    public double BytesPerSecond { get; private set; }
    public string? Error { get; private set; }

    internal CancellationTokenSource? Cts { get; set; }

    public bool IsActive => Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Reconnecting;
    public bool IsCompleted => Status == DownloadStatus.Completed;
    public bool CanRetry => Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    public double Fraction => Total is > 0 ? Math.Clamp((double)Received / Total.Value, 0, 1) : 0;

    public string StatusText => Status switch
    {
        DownloadStatus.Queued => "Waiting…",
        DownloadStatus.Downloading => ProgressText,
        DownloadStatus.Reconnecting => $"Connection lost — retrying…  {SizeText}",
        DownloadStatus.Completed => $"Done  ·  {FormatBytes(Received)}",
        DownloadStatus.Failed => $"Failed: {Error}",
        DownloadStatus.Cancelled => "Cancelled",
        _ => "",
    };

    private string SizeText => Total is > 0 ? $"{FormatBytes(Received)} of {FormatBytes(Total.Value)}" : FormatBytes(Received);

    private string ProgressText
    {
        get
        {
            var parts = new List<string> { SizeText };
            if (BytesPerSecond > 0)
            {
                parts.Add($"{FormatBytes((long)BytesPerSecond)}/s");
                if (Total is > 0)
                {
                    var secondsLeft = (Total.Value - Received) / BytesPerSecond;
                    parts.Add(FormatEta(secondsLeft));
                }
            }
            return string.Join("  ·  ", parts);
        }
    }

    internal void Set(DownloadStatus? status = null, long? received = null, long? total = null,
        double? speed = null, string? error = null)
    {
        if (status is { } s) Status = s;
        if (received is { } r) Received = r;
        if (total is { } t) Total = t;
        if (speed is { } sp) BytesPerSecond = sp;
        if (error is not null || status is not null) Error = error;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public static string FormatBytes(long bytes)
    {
        double size = bytes;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{size:0.0} {units[i]}";
    }

    private static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours} h {ts.Minutes} min left";
        if (ts.TotalMinutes >= 1) return $"{(int)ts.TotalMinutes} min left";
        return $"{Math.Max(1, ts.Seconds)} s left";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Queue of downloads to disk (feature-roadmap.md, Phase 1 "Download to PC").
/// Data goes to "&lt;target&gt;.lcpart" and is renamed when complete. When the
/// connection drops, the download continues from where it stopped (HTTP Range)
/// after a short wait, a few times, before it is marked failed; Retry then
/// continues from the partial file too.
/// </summary>
public sealed class DownloadManager
{
    private const int MaxParallel = 2;
    private const int MaxReconnects = 8;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);

    private readonly ApiClient _api;
    private readonly Func<Task<bool>> _renewSession;
    private readonly Dispatcher _dispatcher;

    /// <param name="renewSession">Signs in again after a 401 (expired session). True = retry.</param>
    public DownloadManager(ApiClient api, Func<Task<bool>> renewSession)
    {
        _api = api;
        _renewSession = renewSession;
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    /// <summary>Newest first.</summary>
    public ObservableCollection<DownloadItem> Items { get; } = [];

    public int ActiveCount => Items.Count(i => i.IsActive);

    /// <summary>An item was added, finished, failed, cancelled or removed (null = several). Raised on the UI thread.</summary>
    public event Action<DownloadItem?>? ItemChanged;

    /// <summary>
    /// A file name in <paramref name="folder"/> that neither exists nor is
    /// the target of another download: "Name.mkv", "Name (1).mkv", …
    /// </summary>
    public string UniquePath(string folder, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var n = 0; ; n++)
        {
            var candidate = Path.Combine(folder, n == 0 ? fileName : $"{stem} ({n}){ext}");
            if (!System.IO.File.Exists(candidate) && !IsTargetOfActive(candidate)) return candidate;
        }
    }

    private bool IsTargetOfActive(string path) =>
        Items.Any(i => i.IsActive && string.Equals(i.TargetPath, path, StringComparison.OrdinalIgnoreCase));

    public DownloadItem Enqueue(FileItem file, string targetPath)
    {
        // The same target already downloading: just show that one.
        var existing = Items.FirstOrDefault(i => i.IsActive &&
            string.Equals(i.TargetPath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;

        var item = new DownloadItem(file, targetPath);
        Items.Insert(0, item);
        ItemChanged?.Invoke(item);
        Pump();
        return item;
    }

    public void Cancel(DownloadItem item)
    {
        if (!item.IsActive) return;
        var wasRunning = item.Cts is not null;
        item.Cts?.Cancel();
        item.Set(DownloadStatus.Cancelled);
        if (!wasRunning) TryDelete(item.PartPath);
        ItemChanged?.Invoke(item);
        Pump();
    }

    public void Retry(DownloadItem item)
    {
        if (!item.CanRetry) return;
        item.Set(DownloadStatus.Queued);
        ItemChanged?.Invoke(item);
        Pump();
    }

    public void Remove(DownloadItem item)
    {
        if (item.IsActive) return;
        Items.Remove(item);
        ItemChanged?.Invoke(item);
    }

    public void ClearFinished()
    {
        foreach (var item in Items.Where(i => !i.IsActive).ToList()) Items.Remove(item);
        ItemChanged?.Invoke(null);
    }

    /// <summary>Stops everything (logout / app exit). Partial files are kept for a later retry.</summary>
    public void CancelAll()
    {
        foreach (var item in Items.Where(i => i.IsActive)) item.Cts?.Cancel();
    }

    private void Pump()
    {
        var running = Items.Count(i => i.Cts is not null);
        // Oldest first: Items is newest-first.
        foreach (var item in Items.Reverse().Where(i => i.Status == DownloadStatus.Queued && i.Cts is null))
        {
            if (running >= MaxParallel) break;
            running++;
            var cts = item.Cts = new CancellationTokenSource();
            item.Set(DownloadStatus.Downloading);
            _ = RunAsync(item, cts);
        }
    }

    private async Task RunAsync(DownloadItem item, CancellationTokenSource cts)
    {
        string? error = null;
        var completed = false;
        try
        {
            await Task.Run(() => DownloadWithRetriesAsync(item, cts.Token), cts.Token);
            completed = true;
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            // Cancel() already set the status; a cancelled download also drops its partial data.
            if (item.Status == DownloadStatus.Cancelled) TryDelete(item.PartPath);
        }
        catch (Exception ex)
        {
            AppLog.Write("downloads.log", $"download {item.File.Id} -> {item.TargetPath} failed: {ex}");
            error = ex is ApiException or IOException or HttpRequestException ? ex.Message : "Unexpected error";
        }
        finally
        {
            item.Cts = null;
            cts.Dispose();
        }

        if (completed) item.Set(DownloadStatus.Completed, speed: 0);
        else if (error is not null) item.Set(DownloadStatus.Failed, speed: 0, error: error);
        else if (item.Status != DownloadStatus.Cancelled) item.Set(DownloadStatus.Failed, speed: 0, error: "Stopped");
        ItemChanged?.Invoke(item);
        Pump();
    }

    // Runs on the thread pool. UI updates go through Post().
    private async Task DownloadWithRetriesAsync(DownloadItem item, CancellationToken ct)
    {
        var reconnects = 0;
        var renewedSession = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var before = PartLength(item);
            try
            {
                await DownloadOnceAsync(item, ct);
                return;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && !renewedSession)
            {
                renewedSession = true;
                if (!await _dispatcher.InvokeAsync(_renewSession).Task.Unwrap())
                    throw new ApiException("Your session expired. Sign in again, then retry.");
            }
            catch (Exception ex) when (IsNetworkError(ex, ct))
            {
                if (PartLength(item) > before) reconnects = 0; // made progress: start counting again
                if (++reconnects > MaxReconnects) throw new IOException("The connection to the server kept dropping.", ex);
                Post(() => item.Set(DownloadStatus.Reconnecting, speed: 0));
                var delay = TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(reconnects - 1, 4)));
                await Task.Delay(delay, ct);
                Post(() => item.Set(DownloadStatus.Downloading));
            }
        }
    }

    private async Task DownloadOnceAsync(DownloadItem item, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(item.TargetPath)!);
        var offset = PartLength(item);

        using var res = await _api.OpenDownloadAsync(item.File.Id, offset, ct);
        if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The partial file is already complete (or bigger than the file now is).
            var size = res.Content.Headers.ContentRange?.Length;
            if (size is long s && offset == s)
            {
                Finish(item);
                return;
            }
            TryDelete(item.PartPath);
            throw new HttpRequestException("Partial download didn't match the file on the server; starting over.");
        }

        long total;
        FileMode mode;
        if (res.StatusCode == HttpStatusCode.PartialContent && res.Content.Headers.ContentRange is { } range && range.From == offset)
        {
            total = range.Length ?? (offset + (res.Content.Headers.ContentLength ?? 0));
            mode = FileMode.Append;
        }
        else
        {
            // Server ignored the Range header: start from the beginning.
            offset = 0;
            total = res.Content.Headers.ContentLength ?? item.File.SizeBytes;
            mode = FileMode.Create;
        }
        Post(() => item.Set(received: offset, total: total > 0 ? total : null));

        await using (var output = new FileStream(item.PartPath, mode, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true))
        await using (var input = await res.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[1 << 16];
            var received = offset;
            var lastReport = DateTime.UtcNow;
            var windowStart = DateTime.UtcNow;
            var windowBytes = 0L;
            double speed = 0;

            while (true)
            {
                int read;
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    stall.CancelAfter(StallTimeout);
                    try
                    {
                        read = await input.ReadAsync(buffer, stall.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("No data from the server for a while.");
                    }
                }
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                windowBytes += read;

                var now = DateTime.UtcNow;
                var windowLength = (now - windowStart).TotalSeconds;
                if (windowLength >= 1)
                {
                    var current = windowBytes / windowLength;
                    speed = speed <= 0 ? current : speed * 0.6 + current * 0.4;
                    windowStart = now;
                    windowBytes = 0;
                }
                if (now - lastReport >= ProgressInterval)
                {
                    lastReport = now;
                    var r = received;
                    var sp = speed;
                    Post(() => item.Set(received: r, speed: sp));
                }
            }

            if (total > 0 && received < total)
                throw new IOException($"Connection closed early ({received} of {total} bytes).");
            Post(() => item.Set(received: received));
        }
        Finish(item);
    }

    private static void Finish(DownloadItem item) => System.IO.File.Move(item.PartPath, item.TargetPath, overwrite: true);

    private static long PartLength(DownloadItem item)
    {
        try
        {
            var info = new FileInfo(item.PartPath);
            return info.Exists ? info.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    // Worth waiting and continuing: the network/server, not the disk or a real HTTP error.
    private static bool IsNetworkError(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex switch
        {
            ApiException api => api.StatusCode is null or >= HttpStatusCode.InternalServerError,
            HttpRequestException => true,
            TimeoutException => true,
            TaskCanceledException => true, // HttpClient timeout
            IOException io => io.InnerException is HttpRequestException or System.Net.Sockets.SocketException
                              || io.Message.StartsWith("Connection closed early"),
            _ => false,
        };

    private void Post(Action action) => _dispatcher.BeginInvoke(action);

    private static void TryDelete(string path)
    {
        try { System.IO.File.Delete(path); } catch { /* best effort */ }
    }
}
