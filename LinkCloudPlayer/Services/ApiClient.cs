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
    private readonly CookieContainer _cookies = new();
    public Uri BaseUri { get; }

    public ApiClient(string baseUrl)
    {
        BaseUri = new Uri(baseUrl);
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = _cookies,
        };
        _http = new HttpClient(handler) { BaseAddress = BaseUri };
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

    public async Task<List<FileItem>> GetFilesAsync()
    {
        var res = await _http.GetAsync("/api/files");
        await EnsureSuccess(res);
        var body = await res.Content.ReadFromJsonAsync<FilesEnvelope>()
            ?? throw new ApiException("Empty response from server");
        return body.Files;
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
        throw new ApiException(message) { StatusCode = res.StatusCode };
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

    private class ErrorEnvelope
    {
        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }
}

public class ApiException(string message) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; set; }
}
