using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>
/// A file's watch state as the server stores it (feature-roadmap.md, Phase 2):
/// resume point, watched and favourite. Also the app's local copy of it.
/// </summary>
public class FileState
{
    /// <summary>Resume point; 0 = none.</summary>
    [JsonPropertyName("position_ms")]
    public long PositionMs { get; set; }

    [JsonPropertyName("duration_ms")]
    public long DurationMs { get; set; }

    [JsonPropertyName("watched")]
    public bool Watched { get; set; }

    [JsonPropertyName("favorite")]
    public bool Favorite { get; set; }

    /// <summary>Orders Continue Watching (most recent first).</summary>
    [JsonPropertyName("last_watched_at")]
    public DateTime? LastWatchedAt { get; set; }

    /// <summary>Client time of the last resume-point write; the server keeps the newest (last-write-wins).</summary>
    [JsonPropertyName("progress_updated_at")]
    public DateTime? ProgressUpdatedAt { get; set; }

    public FileState Clone() => (FileState)MemberwiseClone();
}
