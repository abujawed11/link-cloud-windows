using System.Text.Json.Serialization;

namespace LinkCloudPlayer.Models;

/// <summary>
/// What the server's FFprobe found in a file (<c>media_info</c> in
/// GET /api/files, see docs/library-thumbnails.md). Codec names and language
/// codes are raw FFprobe values; the <c>…Names</c>/<c>…Languages</c> helpers
/// turn them into readable text.
/// </summary>
public sealed class MediaInfo
{
    /// <summary>Display width: already corrected for the pixel aspect ratio and rotation.</summary>
    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    /// <summary>FFprobe codec name, e.g. "hevc"; null for audio files.</summary>
    [JsonPropertyName("videoCodec")]
    public string? VideoCodec { get; set; }

    [JsonPropertyName("audio")]
    public List<MediaTrack> Audio { get; set; } = [];

    [JsonPropertyName("subtitles")]
    public List<MediaTrack> Subtitles { get; set; } = [];

    public string? VideoCodecName => CodecNames.FromFfprobe(VideoCodec);

    public IReadOnlyList<string> AudioCodecNames =>
        Audio.Select(a => CodecNames.FromFfprobe(a.Codec)).OfType<string>().Distinct().ToList();

    public IReadOnlyList<string> AudioLanguages =>
        Audio.Select(a => LanguageNames.FromCode(a.Language)).OfType<string>().Distinct().ToList();

    public IReadOnlyList<string> SubtitleLanguages =>
        Subtitles.Select(s => LanguageNames.FromCode(s.Language) ?? "Unknown").Distinct().ToList();
}

public sealed class MediaTrack
{
    [JsonPropertyName("codec")]
    public string? Codec { get; set; }

    /// <summary>ISO 639 code from the file's tags, or null.</summary>
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("channels")]
    public int? Channels { get; set; }
}

/// <summary>One row of GET /api/files/media-info/active.</summary>
public sealed class MediaStatusItem
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("media_status")]
    public string Status { get; set; } = "none";

    [JsonPropertyName("media_error")]
    public string? Error { get; set; }

    [JsonPropertyName("media_info")]
    public MediaInfo? Info { get; set; }

    [JsonPropertyName("duration_ms")]
    public long? DurationMs { get; set; }

    [JsonPropertyName("thumb_generated_at")]
    public DateTime? ThumbGeneratedAt { get; set; }
}

/// <summary>Readable names for FFprobe's codec names.</summary>
public static class CodecNames
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["h264"] = "H.264", ["hevc"] = "HEVC (H.265)", ["av1"] = "AV1", ["vp9"] = "VP9", ["vp8"] = "VP8",
        ["mpeg4"] = "MPEG-4", ["mpeg2video"] = "MPEG-2", ["mpeg1video"] = "MPEG-1", ["msmpeg4v3"] = "DivX",
        ["wmv3"] = "WMV", ["vc1"] = "VC-1", ["mjpeg"] = "MJPEG", ["theora"] = "Theora", ["prores"] = "ProRes",
        ["aac"] = "AAC", ["ac3"] = "Dolby Digital (AC-3)", ["eac3"] = "Dolby Digital Plus (E-AC-3)",
        ["dts"] = "DTS", ["truehd"] = "Dolby TrueHD", ["mlp"] = "Dolby TrueHD", ["opus"] = "Opus",
        ["vorbis"] = "Vorbis", ["mp3"] = "MP3", ["mp2"] = "MP2", ["flac"] = "FLAC", ["alac"] = "ALAC",
        ["wmav2"] = "WMA", ["wmapro"] = "WMA Pro",
    };

    public static string? FromFfprobe(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        if (Known.TryGetValue(name, out var known)) return known;
        if (name.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase)) return "PCM";
        return name.ToUpperInvariant();
    }
}
