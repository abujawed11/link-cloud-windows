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
        _parsedFromFile = parsed;
        ParseEpisode();
    }

    private readonly string _parsedTitle;
    private readonly int? _parsedYear;
    private readonly TitleParser.Result _parsedFromFile;
    private TitleParser.Result? _episode;
    private string? _episodeTitle;

    public FileItem File { get; private set; }

    /// <summary>A name the user chose (rename) is shown as typed; otherwise the title parsed from the file name.</summary>
    public string Title => File.HasDisplayName ? File.DisplayName!.Trim() : _parsedTitle;
    public int? Year => File.HasDisplayName ? null : _parsedYear;
    public string? Quality { get; }
    public IReadOnlyList<string> FilenameLanguages { get; }

    public string DisplayTitle => IsEpisode
        ? $"{SeriesName} · {EpisodeCode}"
        : Year is int y ? $"{Title} ({y})" : Title;

    // ───── Episodes (feature-roadmap.md, Phase 3) ─────

    /// <summary>
    /// Episode info. A show set by hand (<see cref="FileItem.SeriesName"/>,
    /// PLAN.md "Series") wins: "" takes the video out of any show, a name puts
    /// it into that show, with the season and episode set by hand or else
    /// read from the names. Otherwise it's automatic: a display name that
    /// reads as an episode ("Mirzapur S01E03") wins over the original file
    /// name's, and renaming an episode to just its title ("Bhaukaal") keeps it
    /// in the show.
    /// </summary>
    private void ParseEpisode()
    {
        _episode = null;
        _episodeTitle = null;
        if (!File.IsVideo) return;

        TitleParser.Result? fromName = null;
        string? title = null;
        if (File.HasDisplayName)
        {
            var typed = TitleParser.Parse(File.DisplayName!, hasExtension: false);
            if (typed.IsEpisode)
            {
                fromName = typed;
                title = typed.EpisodeTitle;
            }
        }
        if (fromName is null && _parsedFromFile.IsEpisode)
        {
            fromName = _parsedFromFile;
            title = File.HasDisplayName ? File.DisplayName!.Trim() : _parsedFromFile.EpisodeTitle;
        }

        var byHand = File.SeriesName?.Trim();
        if (byHand is null)
        {
            _episode = fromName;
            _episodeTitle = title;
            return;
        }
        if (byHand.Length == 0) return; // taken out of any show

        _episode = new TitleParser.Result(byHand, fromName?.Year, _parsedFromFile.Quality, _parsedFromFile.Languages,
            File.SeriesSeason ?? fromName?.Season, File.SeriesEpisode ?? fromName?.Episode ?? 0);
        _episodeTitle = title ?? (File.HasDisplayName ? File.DisplayName!.Trim() : null);
    }

    /// <summary>The show was set (or the video taken out of shows) by hand, not read from the name.</summary>
    public bool IsSeriesSetByHand => File.SeriesName is not null;

    /// <summary>A video in a show: its name has an episode tag (S01E03, 1x03, Ep 3…), or it was put in one by hand.</summary>
    public bool IsEpisode => _episode is not null;
    public string SeriesName => _episode?.Title ?? "";
    /// <summary>Groups episodes into one show, ignoring case and punctuation.</summary>
    public string SeriesKey => _episode is null ? "" : TitleParser.SeriesKey(_episode.Title);
    /// <summary>Season from the name; null when it gives only an episode number.</summary>
    public int? Season => _episode?.Season;
    /// <summary>For sorting and season tabs: an episode with no season counts as season 1.</summary>
    public int SeasonNumber => _episode?.Season ?? 1;
    public int EpisodeNumber => _episode?.Episode ?? 0;
    public int? SeriesYear => _episode?.Year;
    public string? EpisodeTitle => _episodeTitle;
    /// <summary>"S1 E3", or "E3" when there is no season.</summary>
    public string EpisodeCode => Season is int s ? $"S{s} E{EpisodeNumber}" : $"E{EpisodeNumber}";
    /// <summary>Episode list heading: "3. Bhaukaal" or "Episode 3".</summary>
    public string EpisodeHeading => EpisodeTitle is { } t ? $"{EpisodeNumber}. {t}" : $"Episode {EpisodeNumber}";
    public string EpisodeMetaLine => string.Join("  ·  ", new[]
    {
        EpisodeCode, Quality, File.SizeLabel, HasLanguages ? string.Join(", ", Languages) : null,
    }.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>Takes the server's updated copy of the file (e.g. after a rename).</summary>
    public void UpdateFile(FileItem file)
    {
        File = file;
        ParseEpisode();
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
