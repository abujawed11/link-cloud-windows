using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>
/// A video's seek-bar preview thumbnails: <c>index.json</c> from
/// GET /api/files/:id/storyboard. Frames are <see cref="TileWidth"/>×<see cref="TileHeight"/>
/// tiles, <see cref="Columns"/>×<see cref="Rows"/> per JPEG sheet, one every
/// <see cref="IntervalSec"/> seconds. See docs/seek-preview-thumbnails.md.
/// </summary>
public class StoryboardManifest
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("generatedAt")] public DateTime GeneratedAt { get; set; }
    [JsonPropertyName("intervalSec")] public double IntervalSec { get; set; }
    [JsonPropertyName("tileWidth")] public int TileWidth { get; set; }
    [JsonPropertyName("tileHeight")] public int TileHeight { get; set; }
    [JsonPropertyName("columns")] public int Columns { get; set; }
    [JsonPropertyName("rows")] public int Rows { get; set; }
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("durationSec")] public double DurationSec { get; set; }
    [JsonPropertyName("sheets")] public int Sheets { get; set; }

    public bool IsValid =>
        IntervalSec > 0 && TileWidth > 0 && TileHeight > 0 && Columns > 0 && Rows > 0 && Count > 0 && Sheets > 0;

    /// <summary>Frame index for a time, clamped to the frames that exist.</summary>
    public int IndexAt(double seconds) => Math.Clamp((int)Math.Floor(seconds / IntervalSec), 0, Count - 1);

    public int SheetOf(int index) => index / (Columns * Rows);

    /// <summary>The tile's pixel rectangle inside its sheet.</summary>
    public System.Windows.Int32Rect TileRect(int index)
    {
        var cell = index % (Columns * Rows);
        return new System.Windows.Int32Rect(cell % Columns * TileWidth, cell / Columns * TileHeight, TileWidth, TileHeight);
    }
}

/// <summary>One row of GET /api/files/storyboards/active.</summary>
public class StoryboardStatusItem
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("storyboard_status")] public string Status { get; set; } = "none";
    [JsonPropertyName("storyboard_progress")] public int Progress { get; set; }
    [JsonPropertyName("storyboard_error")] public string? Error { get; set; }
}
