using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>
/// "The file list changed", pushed by the server over SSE as <c>event: library</c>
/// (SSE_PLAN.md section 4 in the link-cloud repo). Carries ids only; the rows
/// are fetched with GET /api/files?ids=.
/// </summary>
public class LibraryEvent
{
    /// <summary>added | updated | removed</summary>
    [JsonPropertyName("type")] public string Type { get; set; } = "";

    [JsonPropertyName("file_ids")] public List<int> FileIds { get; set; } = [];

    /// <summary>download | hls | upload | restore | rename | trash | delete</summary>
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    /// <summary>A new file from somewhere else (not one of this user's own list actions): worth a toast.</summary>
    [JsonIgnore] public bool IsNewFile => Type == "added" && Reason is "download" or "hls" or "upload";
}
