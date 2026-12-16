using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>
/// An external subtitle file saved on the server for one video
/// (GET/POST /api/files/:id/subtitles), so every device gets it.
/// </summary>
public class SavedSubtitle
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>The file name it was loaded from, e.g. "Movie.en.srt".</summary>
    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    /// <summary>srt, ass, ssa or vtt.</summary>
    [JsonPropertyName("format")]
    public string Format { get; set; } = "srt";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    /// <summary>The one the player turns on by itself (at most one per video).</summary>
    [JsonPropertyName("selected")]
    public bool Selected { get; set; }
}
