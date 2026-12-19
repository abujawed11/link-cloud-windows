using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Services;

// Thin wrapper around the link-cloud backend's HTTP API. Cookie-based auth
// (see backend/src/middleware/auth.js) is handled by HttpClientHandler's own
// CookieContainer, which - unlike a browser - we can also read directly, so
// GetAuthToken() can hand the raw JWT to things that aren't HttpClient (e.g.
// the LibVLC media URL, which can't share this process's cookie jar).
public class ApiClient
{
    private readonly HttpClient _http;
    // The live-updates stream (SSE) stays open for hours, so it can't use
    // _http's 100 s timeout. Same handler, so the same login cookie.
    private readonly HttpClient _streamHttp;
    private readonly HttpClientHandler _handler;
    private readonly CookieContainer _cookies = new();
    public Uri BaseUri { get; }

    public ApiClient(string baseUrl)
    {
        BaseUri = new Uri(baseUrl);
        _handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = _cookies,
        };
        _http = new HttpClient(_handler, disposeHandler: false) { BaseAddress = BaseUri };
        _streamHttp = new HttpClient(_handler, disposeHandler: false)
        {
            BaseAddress = BaseUri,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<User> LoginAsync(string email, string password)
    {
        var res = await _http.PostAsJsonAsync("/api/auth/login", new { email, password });
        await EnsureSuccess(res);
        var body = await res.Content.ReadFromJsonAsync<UserEnvelope>()
            ?? throw new ApiException("Empty response from server");
        return body.User;
    }

    public async Task<User?> MeAsync()
    {
        var res = await _http.GetAsync("/api/auth/me");
        if (res.StatusCode == HttpStatusCode.Unauthorized) return null;
        await EnsureSuccess(res);
        var body = await res.Content.ReadFromJsonAsync<UserEnvelope>();
        return body?.User;
    }

    /// <param name="includeState">Also return each file's watch state (Phase 2).</param>
    public async Task<List<FileItem>> GetFilesAsync(bool includeState = false)
    {
        var res = await _http.GetAsync(includeState ? "/api/files?include=state" : "/api/files");
        await EnsureSuccess(res);
        var body = await res.Content.ReadFromJsonAsync<FilesEnvelope>()
            ?? throw new ApiException("Empty response from server");
        return body.Files;
    }

    /// <summary>
    /// Just these files (the user's own, not trashed), for a live update.
    /// An id missing from the answer means the file is gone or in the Trash.
    /// The server takes at most 200 ids per call; this splits longer lists.
    /// </summary>
    public async Task<List<FileItem>> GetFilesAsync(IEnumerable<int> ids, bool includeState, CancellationToken ct = default)
    {
        var all = new List<FileItem>();
        foreach (var chunk in ids.Distinct().Chunk(200))
        {
            var query = $"/api/files?ids={string.Join(",", chunk)}{(includeState ? "&include=state" : "")}";
            var res = await _http.GetAsync(query, ct);
            await EnsureSuccess(res);
            all.AddRange((await res.Content.ReadFromJsonAsync<FilesEnvelope>(ct))?.Files ?? []);
        }
        return all;
    }

    // ───────── Live updates (SSE_PLAN.md in the link-cloud repo) ─────────

    /// <summary>
    /// Opens GET /api/jobs/events (Server-Sent Events). Only the headers are
    /// read; the caller reads the body line by line and disposes the response.
    /// Throws <see cref="ApiException"/> (StatusCode 401 when the session expired).
    /// </summary>
    public async Task<HttpResponseMessage> OpenEventStreamAsync(CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/jobs/events");
        req.Headers.Accept.ParseAdd("text/event-stream");
        req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var res = await _streamHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            try { await EnsureSuccess(res); }
            finally { res.Dispose(); }
        }
        return res;
    }

    // ───────── Rename / Trash (feature-roadmap.md, Phase 1) ─────────

    /// <summary>Sets the display name; null resets it to the original file name.</summary>
    public async Task<FileItem> RenameAsync(int fileId, string? displayName)
    {
        var res = await _http.PatchAsJsonAsync($"/api/files/{fileId}", new { display_name = displayName });
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<FileEnvelope>())?.File
            ?? throw new ApiException("Empty response from server");
    }

    /// <summary>Moves to the Trash, or with <paramref name="permanent"/> deletes for good.</summary>
    public async Task DeleteFileAsync(int fileId, bool permanent = false)
    {
        var res = await _http.DeleteAsync($"/api/files/{fileId}{(permanent ? "?permanent=1" : "")}");
        await EnsureSuccess(res);
    }

    public async Task<List<FileItem>> GetTrashAsync()
    {
        var res = await _http.GetAsync("/api/files/trash");
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<FilesEnvelope>())?.Files ?? [];
    }

    public async Task<FileItem> RestoreAsync(int fileId)
    {
        var res = await _http.PostAsync($"/api/files/{fileId}/restore", null);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<FileEnvelope>())?.File
            ?? throw new ApiException("Empty response from server");
    }

    public async Task EmptyTrashAsync()
    {
        var res = await _http.DeleteAsync("/api/files/trash");
        await EnsureSuccess(res);
    }

    /// <summary>action = "trash" | "restore" | "delete". Returns the ids actually changed.</summary>
    public async Task<List<int>> BulkAsync(string action, IEnumerable<int> ids)
    {
        var res = await _http.PostAsJsonAsync("/api/files/bulk", new { action, ids = ids.ToArray() });
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<BulkEnvelope>())?.Ids ?? [];
    }

    // ───────── Shows set by hand (PLAN.md, "Series") ─────────

    /// <summary>
    /// Puts files into a show, or takes them out (<c>POST /api/files/series</c>).
    /// Returns the saved files (without watch state); files that are gone are left out.
    /// </summary>
    public async Task<List<FileItem>> SetSeriesAsync(IReadOnlyCollection<SeriesAssignment> items)
    {
        var all = new List<FileItem>();
        foreach (var chunk in items.Chunk(500))
        {
            var body = new
            {
                items = chunk.Select(i => new
                {
                    id = i.FileId,
                    series_name = i.SeriesName,
                    series_season = i.Season,
                    series_episode = i.Episode,
                }).ToArray(),
            };
            var res = await _http.PostAsJsonAsync("/api/files/series", body);
            await EnsureSuccess(res);
            all.AddRange((await res.Content.ReadFromJsonAsync<FilesEnvelope>())?.Files ?? []);
        }
        return all;
    }

    // ───────── Seek-bar previews (docs/seek-preview-thumbnails.md) ─────────

    /// <summary>Generate now / Retry; <paramref name="force"/> regenerates a ready one.</summary>
    public async Task<FileItem> GenerateStoryboardAsync(int fileId, bool force = false)
    {
        var res = await _http.PostAsJsonAsync($"/api/files/{fileId}/storyboard", new { force });
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<FileEnvelope>())?.File
            ?? throw new ApiException("Empty response from server");
    }

    /// <summary>Queues every video without a storyboard. Returns how many were queued.</summary>
    public async Task<int> GenerateMissingStoryboardsAsync()
    {
        var res = await _http.PostAsync("/api/files/storyboards/generate-missing", null);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<QueuedEnvelope>())?.Queued ?? 0;
    }

    /// <summary>Files whose storyboard is queued or being made, plus <paramref name="ids"/> whatever their status.</summary>
    public async Task<List<StoryboardStatusItem>> GetStoryboardStatusAsync(IEnumerable<int> ids, CancellationToken ct = default)
    {
        var list = string.Join(",", ids.Take(200));
        var res = await _http.GetAsync($"/api/files/storyboards/active{(list.Length > 0 ? $"?ids={list}" : "")}", ct);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<StoryboardStatusEnvelope>(ct))?.Files ?? [];
    }

    /// <summary>The storyboard's index.json, or null when the video has none (yet).</summary>
    public async Task<StoryboardManifest?> GetStoryboardManifestAsync(int fileId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"/api/files/{fileId}/storyboard", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccess(res);
        return await res.Content.ReadFromJsonAsync<StoryboardManifest>(ct);
    }

    /// <summary>One sprite sheet (JPEG bytes).</summary>
    public async Task<byte[]> GetStoryboardSheetAsync(int fileId, int sheet, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"/api/files/{fileId}/storyboard/{sheet}.jpg", ct);
        await EnsureSuccess(res);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    // ───────── Library thumbnails + media info (docs/library-thumbnails.md) ─────────

    /// <summary>Files whose thumbnail/media info is queued or being made, plus <paramref name="ids"/> whatever their status.</summary>
    public async Task<List<MediaStatusItem>> GetMediaInfoStatusAsync(IEnumerable<int> ids, CancellationToken ct = default)
    {
        var list = string.Join(",", ids.Take(200));
        var res = await _http.GetAsync($"/api/files/media-info/active{(list.Length > 0 ? $"?ids={list}" : "")}", ct);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<MediaStatusEnvelope>(ct))?.Files ?? [];
    }

    /// <summary>Makes the thumbnail and media info again. Returns the updated file.</summary>
    public async Task<FileItem> RegenerateMediaInfoAsync(int fileId)
    {
        var res = await _http.PostAsync($"/api/files/{fileId}/media-info", null);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<FileEnvelope>())?.File
            ?? throw new ApiException("Empty response from server");
    }

    /// <summary>The thumbnail JPEG, or null when the file has none.</summary>
    public async Task<byte[]?> GetThumbnailAsync(int fileId, DateTime generatedAt, CancellationToken ct = default)
    {
        // v names this exact version, so the server lets it be cached for good.
        var v = generatedAt.ToUniversalTime().ToString("yyyyMMddTHHmmssZ");
        var res = await _http.GetAsync($"/api/files/{fileId}/thumbnail?v={v}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccess(res);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    // ───────── Share links ─────────

    /// <param name="expiresInSeconds">How long the link works.</param>
    public async Task<ShareLink> CreateShareAsync(int fileId, long expiresInSeconds, bool allowDownload)
    {
        var res = await _http.PostAsJsonAsync($"/api/files/{fileId}/share",
            new { expires_in = expiresInSeconds, allow_download = allowDownload });
        await EnsureSuccess(res);
        return await res.Content.ReadFromJsonAsync<ShareLink>()
            ?? throw new ApiException("Empty response from server");
    }

    public async Task<List<ShareLink>> GetSharesAsync(int fileId)
    {
        var res = await _http.GetAsync($"/api/shares?file_id={fileId}");
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<SharesEnvelope>())?.Shares ?? [];
    }

    public async Task RevokeShareAsync(int shareId)
    {
        var res = await _http.DeleteAsync($"/api/shares/{shareId}");
        await EnsureSuccess(res);
    }

    // ───────── Watch state (Phase 2) ─────────
    // Each returns the state the server ended up with - which is another
    // PC's, if this write was older (last-write-wins on clientUpdatedAt).
    // "Remove from Continue Watching" is a PUT with position 0, so it goes
    // through the same last-write-wins rule.

    public async Task<FileState?> PutProgressAsync(int fileId, long positionMs, long durationMs,
        DateTime clientUpdatedAt, DateTime? lastWatchedAt, CancellationToken ct)
    {
        var res = await _http.PutAsJsonAsync($"/api/files/{fileId}/state", new
        {
            position_ms = positionMs,
            duration_ms = durationMs,
            client_updated_at = clientUpdatedAt,
            last_watched_at = lastWatchedAt,
        }, ct);
        return await ReadState(res, ct);
    }

    /// <summary>Sets watched and/or favourite; null leaves a flag as it is.</summary>
    public async Task<FileState?> PatchStateAsync(int fileId, bool? watched, bool? favorite,
        DateTime clientUpdatedAt, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["client_updated_at"] = clientUpdatedAt };
        if (watched is bool w) body["watched"] = w;
        if (favorite is bool f) body["favorite"] = f;
        var res = await _http.PatchAsJsonAsync($"/api/files/{fileId}/state", body, ct);
        return await ReadState(res, ct);
    }

    public record ImportItem(
        [property: JsonPropertyName("file_id")] int FileId,
        [property: JsonPropertyName("position_ms")] long PositionMs,
        [property: JsonPropertyName("duration_ms")] long DurationMs,
        [property: JsonPropertyName("updated_at")] DateTime UpdatedAt);

    /// <summary>One-time upload of the old local progress.json. Returns how many were imported.</summary>
    public async Task<int> ImportProgressAsync(IReadOnlyCollection<ImportItem> items, CancellationToken ct)
    {
        var res = await _http.PostAsJsonAsync("/api/state/import", new { items }, ct);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<ImportEnvelope>(ct))?.Imported ?? 0;
    }

    private static async Task<FileState?> ReadState(HttpResponseMessage res, CancellationToken ct)
    {
        using (res)
        {
            await EnsureSuccess(res);
            return (await res.Content.ReadFromJsonAsync<StateEnvelope>(ct))?.State;
        }
    }

    // ───────── External subtitles (saved per video, shared by every device) ─────────

    public async Task<List<SavedSubtitle>> GetSubtitlesAsync(int fileId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"/api/files/{fileId}/subtitles", ct);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<SubtitlesEnvelope>(ct))?.Subtitles ?? [];
    }

    /// <summary>Saves a subtitle file for the video; the server makes it the selected one.</summary>
    public async Task<SavedSubtitle> UploadSubtitleAsync(int fileId, string fileName, byte[] bytes, CancellationToken ct = default)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        var res = await _http.PostAsync($"/api/files/{fileId}/subtitles?name={Uri.EscapeDataString(fileName)}", content, ct);
        await EnsureSuccess(res);
        return (await res.Content.ReadFromJsonAsync<SubtitleEnvelope>(ct))?.Subtitle
            ?? throw new ApiException("Empty response from server");
    }

    public async Task<byte[]> GetSubtitleBytesAsync(int fileId, int subtitleId, CancellationToken ct = default)
    {
        var res = await _http.GetAsync($"/api/files/{fileId}/subtitles/{subtitleId}", ct);
        await EnsureSuccess(res);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Which saved subtitle the player turns on by itself; null = none.</summary>
    public async Task SelectSubtitleAsync(int fileId, int? subtitleId, CancellationToken ct = default)
    {
        var res = await _http.PutAsJsonAsync($"/api/files/{fileId}/subtitles/selected", new { subtitle_id = subtitleId }, ct);
        await EnsureSuccess(res);
    }

    public async Task DeleteSubtitleAsync(int fileId, int subtitleId, CancellationToken ct = default)
    {
        var res = await _http.DeleteAsync($"/api/files/{fileId}/subtitles/{subtitleId}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return; // already gone
        await EnsureSuccess(res);
    }

    // ───────── Downloads ─────────

    /// <summary>
    /// Starts GET /api/files/:id/download (cookie auth) from byte
    /// <paramref name="fromByte"/>. Only the headers are read; the caller
    /// reads the body and disposes the response.
    /// </summary>
    public async Task<HttpResponseMessage> OpenDownloadAsync(int fileId, long fromByte, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{fileId}/download");
        if (fromByte > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(fromByte, null);
        var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            try { await EnsureSuccess(res); }
            finally { res.Dispose(); }
        }
        return res;
    }

    // The JWT cookie's raw value, so a non-HttpClient consumer (LibVLC) can
    // authenticate by query string instead - see PLAN.md's backend change.
    public string? GetAuthToken()
    {
        var cookies = _cookies.GetCookies(BaseUri);
        return cookies["token"]?.Value;
    }

    public string BuildStreamUrl(int fileId)
    {
        var token = GetAuthToken();
        var url = new Uri(BaseUri, $"/api/files/{fileId}/stream");
        return token is null ? url.ToString() : $"{url}?token={Uri.EscapeDataString(token)}";
    }

    private static async Task EnsureSuccess(HttpResponseMessage res)
    {
        if (res.IsSuccessStatusCode) return;
        string message = $"Request failed ({(int)res.StatusCode})";
        try
        {
            var err = await res.Content.ReadFromJsonAsync<ErrorEnvelope>();
            if (!string.IsNullOrWhiteSpace(err?.Error)) message = err!.Error;
        }
        catch { /* body wasn't JSON - keep the generic message */ }
        throw new ApiException(message) { StatusCode = res.StatusCode, ServerMessage = message };
    }

    private class UserEnvelope
    {
        [JsonPropertyName("user")]
        public User User { get; set; } = new();
    }

    private class FilesEnvelope
    {
        [JsonPropertyName("files")]
        public List<FileItem> Files { get; set; } = [];
    }

    private class FileEnvelope
    {
        [JsonPropertyName("file")]
        public FileItem? File { get; set; }
    }

    private class BulkEnvelope
    {
        [JsonPropertyName("ids")]
        public List<int> Ids { get; set; } = [];
    }

    private class SharesEnvelope
    {
        [JsonPropertyName("shares")]
        public List<ShareLink> Shares { get; set; } = [];
    }

    private class StateEnvelope
    {
        [JsonPropertyName("state")]
        public FileState? State { get; set; }
    }

    private class ImportEnvelope
    {
        [JsonPropertyName("imported")]
        public int Imported { get; set; }
    }

    private class QueuedEnvelope
    {
        [JsonPropertyName("queued")]
        public int Queued { get; set; }
    }

    private class StoryboardStatusEnvelope
    {
        [JsonPropertyName("files")]
        public List<StoryboardStatusItem> Files { get; set; } = [];
    }

    private class MediaStatusEnvelope
    {
        [JsonPropertyName("files")]
        public List<MediaStatusItem> Files { get; set; } = [];
    }

    private class SubtitlesEnvelope
    {
        [JsonPropertyName("subtitles")]
        public List<SavedSubtitle> Subtitles { get; set; } = [];
    }

    private class SubtitleEnvelope
    {
        [JsonPropertyName("subtitle")]
        public SavedSubtitle? Subtitle { get; set; }
    }

    private class ErrorEnvelope
    {
        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }
}

public class ApiException(string message) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; set; }

    /// <summary>The server's "error" text, e.g. "File not found" (a missing file) vs "Not found" (no such route).</summary>
    public string? ServerMessage { get; set; }
}

/// <summary>
/// One file's show, set by hand. <paramref name="SeriesName"/>: null = automatic
/// (read from the name), "" = not part of any show, text = in this show.
/// Season and episode: null = from the name.
/// </summary>
public sealed record SeriesAssignment(int FileId, string? SeriesName, int? Season, int? Episode)
{
    /// <summary>What the file has now, for Undo.</summary>
    public static SeriesAssignment Current(FileItem file) =>
        new(file.Id, file.SeriesName, file.SeriesSeason, file.SeriesEpisode);
}
