using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

public class FileItem
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("original_name")]
    public string OriginalName { get; set; } = "";

    /// <summary>Name the user gave it (rename); null = use <see cref="OriginalName"/>.</summary>
    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    /// <summary>
    /// Show set by hand (PLAN.md, "Series"): null = read from the name,
    /// "" = not part of any show, text = in this show. Older servers don't send it.
    /// </summary>
    [JsonPropertyName("series_name")]
    public string? SeriesName { get; set; }

    /// <summary>Season set by hand; null = from the name. Only used with a <see cref="SeriesName"/>.</summary>
    [JsonPropertyName("series_season")]
    public int? SeriesSeason { get; set; }

    /// <summary>Episode number set by hand; null = from the name. Only used with a <see cref="SeriesName"/>.</summary>
    [JsonPropertyName("series_episode")]
    public int? SeriesEpisode { get; set; }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; set; }

    [JsonPropertyName("source_url")]
    public string SourceUrl { get; set; } = "";

    [JsonPropertyName("created_at")]
    public DateTime CreatedAt { get; set; }

    /// <summary>Only set for files listed from the Trash.</summary>
    [JsonPropertyName("deleted_at")]
    public DateTime? DeletedAt { get; set; }

    /// <summary>When the Trash sweep deletes it for good (Trash listing only).</summary>
    [JsonPropertyName("purge_at")]
    public DateTime? PurgeAt { get; set; }

    /// <summary>Watch state, when listed with <c>?include=state</c> (null = never played or marked).</summary>
    [JsonPropertyName("state")]
    public FileState? State { get; set; }

    /// <summary>
    /// Seek-bar preview thumbnails: "none" | "queued" | "processing" | "ready" | "failed"
    /// (docs/seek-preview-thumbnails.md). Older servers don't send it: treated as "none".
    /// </summary>
    [JsonPropertyName("storyboard_status")]
    public string StoryboardStatus { get; set; } = "none";

    /// <summary>0–100 while <see cref="StoryboardStatus"/> is "processing".</summary>
    [JsonPropertyName("storyboard_progress")]
    public int StoryboardProgress { get; set; }

    /// <summary>Why generation failed (status "failed").</summary>
    [JsonPropertyName("storyboard_error")]
    public string? StoryboardError { get; set; }

    // ───── Library thumbnail + media info (docs/library-thumbnails.md) ─────

    /// <summary>"none" | "queued" | "processing" | "ready" | "failed". Older servers don't send it.</summary>
    [JsonPropertyName("media_status")]
    public string MediaStatus { get; set; } = "none";

    /// <summary>Why reading the file failed (status "failed").</summary>
    [JsonPropertyName("media_error")]
    public string? MediaError { get; set; }

    /// <summary>Resolution, codecs and languages, once the server has read them.</summary>
    [JsonPropertyName("media_info")]
    public MediaInfo? MediaInfo { get; set; }

    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; set; }

    /// <summary>When the thumbnail was made; null = no thumbnail. Part of its cache key.</summary>
    [JsonPropertyName("thumb_generated_at")]
    public DateTime? ThumbGeneratedAt { get; set; }

    public bool MediaBusy => MediaStatus is "queued" or "processing";

    public bool StoryboardReady => StoryboardStatus == "ready";
    public bool StoryboardBusy => StoryboardStatus is "queued" or "processing";

    public bool HasDisplayName =>!string.IsNullOrWhiteSpace(DisplayName);

    /// <summary>
    /// File name to save a download under: the display name plus the original
    /// extension (decision 5 in feature-roadmap.md), else the original name.
    /// Characters Windows doesn't allow in file names are replaced.
    /// </summary>
    public string DownloadFileName
    {
        get
        {
            var name = OriginalName;
            if (HasDisplayName)
            {
                var ext = System.IO.Path.GetExtension(OriginalName);
                var display = DisplayName!.Trim();
                name = display.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? display : display + ext;
            }
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var clean = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
            return clean.Length > 0 ? clean : "download";
        }
    }

    public bool IsVideo => (MimeType ?? "").StartsWith("video/");
    public bool IsAudio => (MimeType ?? "").StartsWith("audio/");

    public string SizeLabel
    {
        get
        {
            double size = SizeBytes;
            string[] units = ["B", "KB", "MB", "GB"];
            int i = 0;
            while (size >= 1024 && i < units.Length - 1)
            {
                size /= 1024;
                i++;
            }
            return $"{size:0.#} {units[i]}";
        }
    }
}
