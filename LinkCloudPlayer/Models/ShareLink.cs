using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>A share link (POST /api/files/:id/share, GET /api/shares).</summary>
public class ShareLink
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("file_id")]
    public int FileId { get; set; }

    [JsonPropertyName("allow_download")]
    public bool AllowDownload { get; set; }

    [JsonPropertyName("expires_at")]
    public DateTime? ExpiresAt { get; set; }

    [JsonPropertyName("hits")]
    public int Hits { get; set; }

    [JsonPropertyName("created_at")]
    public DateTime CreatedAt { get; set; }

    /// <summary>Only returned when the link is created; the server keeps just a hash of the token.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("download_url")]
    public string? DownloadUrl { get; set; }

    public string ExpiresLabel
    {
        get
        {
            if (ExpiresAt is not DateTime at) return "Never expires";
            var left = at.ToUniversalTime() - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return "Expired";
            if (left.TotalDays >= 2) return $"Expires in {(int)Math.Round(left.TotalDays)} days";
            if (left.TotalHours >= 2) return $"Expires in {(int)Math.Round(left.TotalHours)} hours";
            return $"Expires in {Math.Max(1, (int)Math.Round(left.TotalMinutes))} min";
        }
    }

    public string Summary =>
        $"{ExpiresLabel} · {(AllowDownload ? "download allowed" : "stream only")} · {Hits} view{(Hits == 1 ? "" : "s")}";
}
