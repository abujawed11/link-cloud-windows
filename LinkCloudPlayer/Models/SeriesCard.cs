using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace LinkCloudPlayer.Models;

/// <summary>
/// One show in the library: every episode whose name gives the same show
/// (feature-roadmap.md, Phase 3, "Series view"). Made from the library's
/// <see cref="FileCard"/>s, so watch state, thumbnails and menus stay the
/// episodes' own. Grouping is by <see cref="FileCard.SeriesKey"/>.
/// </summary>
public sealed class SeriesCard : INotifyPropertyChanged
{
    public SeriesCard(string key) => Key = key;

    public string Key { get; }

    /// <summary>Season, then episode; the newest copy first when an episode is there twice.</summary>
    public IReadOnlyList<FileCard> Episodes { get; private set; } = [];

    /// <summary>The show's name as most of its episodes spell it.</summary>
    public string Name { get; private set; } = "";

    public void SetEpisodes(IEnumerable<FileCard> episodes)
    {
        Episodes = episodes
            .OrderBy(e => e.SeasonNumber)
            .ThenBy(e => e.EpisodeNumber)
            .ThenByDescending(e => e.File.CreatedAt)
            .ToList();
        Name = Episodes
            .GroupBy(e => e.SeriesName)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Max(e => e.File.CreatedAt))
            .First().Key;
        Refresh();
    }

    public IReadOnlyList<int> Seasons => Episodes.Select(e => e.SeasonNumber).Distinct().Order().ToList();

    /// <summary>
    /// The episode "Play" starts: the one watched part-way most recently;
    /// else the first unwatched one after the last watched; else the first.
    /// </summary>
    public FileCard NextUp
    {
        get
        {
            var resumable = Episodes.Where(e => e.HasProgress).MaxBy(e => e.Progress!.UpdatedAt);
            if (resumable is not null) return resumable;
            var lastWatched = -1;
            for (var i = 0; i < Episodes.Count; i++)
                if (Episodes[i].IsWatched) lastWatched = i;
            return Episodes.Skip(lastWatched + 1).FirstOrDefault(e => !e.IsWatched)
                   ?? Episodes.FirstOrDefault(e => !e.IsWatched)
                   ?? Episodes[0];
        }
    }

    public ImageSource? Thumbnail => NextUp.Thumbnail ?? Episodes.FirstOrDefault(e => e.Thumbnail is not null)?.Thumbnail;

    public int WatchedCount => Episodes.Count(e => e.IsWatched);
    public bool IsWatched => Episodes.Count > 0 && WatchedCount == Episodes.Count;
    public bool IsFavorite => Episodes.All(e => e.IsFavorite);
    public DateTime LatestAdded => Episodes.Max(e => e.File.CreatedAt);

    public string CountLabel => Episodes.Count == 1 ? "1 EPISODE" : $"{Episodes.Count} EPISODES";

    /// <summary>"2018 · Season 1 · 3 episodes · 4.2 GB" or "… · 2 seasons · 14 episodes · …".</summary>
    public string MetaLine
    {
        get
        {
            var seasons = Seasons;
            var year = Episodes.Select(e => e.SeriesYear).FirstOrDefault(y => y is not null);
            var episodes = Episodes.Count == 1 ? "1 episode" : $"{Episodes.Count} episodes";
            var size = Episodes.Sum(e => e.File.SizeBytes);
            return string.Join("  ·  ", new[]
            {
                year?.ToString(),
                seasons.Count == 1 ? $"Season {seasons[0]}" : $"{seasons.Count} seasons",
                episodes,
                Services.DownloadItem.FormatBytes(size),
            }.Where(s => !string.IsNullOrEmpty(s)));
        }
    }

    /// <summary>Under the poster: where you are in the show. Empty before the first episode.</summary>
    public string StatusLine
    {
        get
        {
            var next = NextUp;
            if (next.HasProgress)
                return next.RemainingLabel.Length > 0 ? $"Resume {next.EpisodeCode}  ·  {next.RemainingLabel}" : $"Resume {next.EpisodeCode}";
            if (IsWatched) return "All watched";
            if (WatchedCount > 0) return $"{WatchedCount} of {Episodes.Count} watched  ·  Next: {next.EpisodeCode}";
            return "";
        }
    }
    public bool HasStatus => StatusLine.Length > 0;

    /// <summary>The Play button: "Resume S1 E3" / "Play S1 E4".</summary>
    public string PlayLabel => NextUp.HasProgress ? $"Resume {NextUp.EpisodeCode}" : $"Play {NextUp.EpisodeCode}";

    // The poster's progress bar is the next-up episode's.
    public bool HasProgress => NextUp.HasProgress;
    public GridLength ProgressDone => NextUp.ProgressDone;
    public GridLength ProgressLeft => NextUp.ProgressLeft;

    /// <summary>An episode's thumbnail, watch state or name changed.</summary>
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public event PropertyChangedEventHandler? PropertyChanged;
}
