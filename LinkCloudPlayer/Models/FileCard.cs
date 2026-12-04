using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using LinkCloudPlayer.Services;

namespace LinkCloudPlayer.Models;

/// <summary>View model for one tile in the library.</summary>
public class FileCard : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private WatchProgress? _progress;
    private bool _isSelected;

    public FileCard(FileItem file)
    {
        File = file;
        var parsed = TitleParser.Parse(file.OriginalName);
        Quality = parsed.Quality;
        FilenameLanguages = parsed.Languages;
        _parsedTitle = parsed.Title;
        _parsedYear = parsed.Year;
    }

    private readonly string _parsedTitle;
    private readonly int? _parsedYear;

    public FileItem File { get; private set; }

    /// <summary>A name the user chose (rename) is shown as typed; otherwise the title parsed from the file name.</summary>
    public string Title => File.HasDisplayName ? File.DisplayName!.Trim() : _parsedTitle;
    public int? Year => File.HasDisplayName ? null : _parsedYear;
    public string? Quality { get; }
    public IReadOnlyList<string> FilenameLanguages { get; }

    public string DisplayTitle => Year is int y ? $"{Title} ({y})" : Title;

    /// <summary>Takes the server's updated copy of the file (e.g. after a rename).</summary>
    public void UpdateFile(FileItem file)
    {
        File = file;
        RaiseAll();
    }

    /// <summary>Ticked in multi-select.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
    public bool IsPlayable => File.IsVideo || File.IsAudio;

    /// <summary>Resolution, codecs and languages, read by the server (null until then).</summary>
    public MediaInfo? Info => File.MediaInfo;

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; RaiseAll(); }
    }

    public WatchProgress? Progress => _progress;

    /// <summary>Marked as watched, or played past 95% (on any PC).</summary>
    public bool IsWatched { get; private set; }

    /// <summary>In "My List".</summary>
    public bool IsFavorite { get; private set; }

    /// <summary>Takes the file's watch state (resume point, watched, favourite).</summary>
    public void ApplyState(FileState? state)
    {
        _progress = state is { PositionMs: > 0 }
            ? new WatchProgress
            {
                PositionMs = state.PositionMs,
                DurationMs = state.DurationMs,
                UpdatedAt = state.LastWatchedAt ?? state.ProgressUpdatedAt ?? DateTime.MinValue,
            }
            : null;
        IsWatched = state?.Watched == true;
        IsFavorite = state?.Favorite == true;
        RaiseAll();
    }

    public bool HasThumbnail => _thumbnail is not null;
    public bool HasProgress => _progress?.IsResumable == true;

    public long DurationMs => File.DurationMs > 0 ? File.DurationMs.Value : _progress?.DurationMs ?? 0;
    public string? DurationLabel => DurationMs > 0 ? FormatDuration(DurationMs) : null;

    public IReadOnlyList<string> Languages =>
        Info?.AudioLanguages is { Count: > 0 } langs ? langs : FilenameLanguages;
    public string LanguagesLabel => string.Join("  ·  ", Languages);
    public bool HasLanguages => Languages.Count > 0;

    public string MetaLine => string.Join("  ·  ", new[]
    {
        Year?.ToString(), Quality, DurationLabel, File.SizeLabel,
    }.Where(s => !string.IsNullOrEmpty(s)));

    public GridLength ProgressDone => new(HasProgress ? _progress!.Fraction : 0, GridUnitType.Star);
    public GridLength ProgressLeft => new(HasProgress ? 1 - _progress!.Fraction : 1, GridUnitType.Star);

    public long ResumePositionMs => HasProgress ? _progress!.PositionMs : 0;
    public string ResumeLabel => HasProgress ? $"Resume from {FormatClock(_progress!.PositionMs)}" : "";
    public string RemainingLabel => HasProgress && _progress!.DurationMs > 0
        ? $"{FormatDuration(_progress.DurationMs - _progress.PositionMs)} left"
        : "";

    public static string FormatDuration(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(ms, 0));
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m";
        return $"{ts.Seconds}s";
    }

    public static string FormatClock(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(ms, 0));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    // ───── Seek-bar previews (docs/seek-preview-thumbnails.md) ─────

    /// <summary>Poster badge while the server makes this video's storyboard; null otherwise.</summary>
    public string? StoryboardBadge => File.StoryboardStatus switch
    {
        "processing" => $"Previews {File.StoryboardProgress}%",
        "queued" => "Previews queued",
        _ => null,
    };
    public bool HasStoryboardBadge => StoryboardBadge is not null;

    /// <summary>The Details row: what state this video's previews are in.</summary>
    public string StoryboardLabel => File.StoryboardStatus switch
    {
        "ready" => "Ready",
        "processing" => $"Generating… {File.StoryboardProgress}%",
        "queued" => "Queued",
        "failed" => string.IsNullOrWhiteSpace(File.StoryboardError) ? "Failed" : $"Failed: {File.StoryboardError}",
        _ => "None",
    };

    public void NotifyStoryboardChanged() => RaiseAll();

    /// <summary>The server's thumbnail / media info status changed.</summary>
    public void NotifyMediaChanged() => RaiseAll();

    public event PropertyChangedEventHandler? PropertyChanged;
    private void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}
