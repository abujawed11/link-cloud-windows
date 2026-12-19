using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views;

// Shows (feature-roadmap.md, Phase 3, "Series view"): episodes of the same
// show are one card in the library, which opens the show's page with a tab
// per season and the episode list. Grouping is automatic, from the names
// (TitleParser); renaming a file to "Show S01E03" puts it into a show.
public partial class LibraryView
{
    private readonly Dictionary<string, SeriesCard> _series = new(StringComparer.Ordinal);
    private SeriesCard? _openSeries;
    private int _openSeason;
    private double _savedSeriesScrollOffset;

    /// <summary>Regroups the library's episodes into shows, keeping each show's card object.</summary>
    private void UpdateSeries()
    {
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _store.Cards.Where(c => c.IsEpisode).GroupBy(c => c.SeriesKey))
        {
            live.Add(group.Key);
            if (!_series.TryGetValue(group.Key, out var show)) _series[group.Key] = show = new SeriesCard(group.Key);
            show.SetEpisodes(group);
        }
        foreach (var key in _series.Keys.Where(k => !live.Contains(k)).ToList()) _series.Remove(key);
    }

    // ───────────────────────── Show card ─────────────────────────

    private void OnSeriesClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SeriesCard show) return;
        Focus();
        OpenSeries(show);
    }

    private void OnSeriesRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SeriesCard show) return;
        e.Handled = true;
        MenuBuilder.OpenAtPointer(BuildSeriesMenu(show), fe);
    }

    private void OnSeriesMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SeriesCard show) return;
        e.Handled = true;
        MenuBuilder.OpenBelow(BuildSeriesMenu(show), fe);
    }

    /// <summary>Actions on every episode of the show at once; single episodes have their own menu on the show's page.</summary>
    private ContextMenu BuildSeriesMenu(SeriesCard show)
    {
        var next = show.NextUp;
        var episodes = show.Episodes.ToList();
        var n = episodes.Count;
        var menu = new MenuBuilder();
        menu.Item(Glyphs.Play, show.PlayLabel, () => Play(next, next.ResumePositionMs));
        if (next.HasProgress) menu.Item(Glyphs.PlayFromStart, $"Play {next.EpisodeCode} from beginning", () => Play(next, 0));
        menu.Item(Glyphs.TvShows, "Open series", () => OpenSeries(show));
        menu.Separator();
        if (show.IsFavorite)
            menu.Item(Glyphs.FavoriteFilled, "Remove all episodes from My List", () => SetFavorite(episodes, false));
        else
            menu.Item(Glyphs.Favorite, "Add all episodes to My List", () => SetFavorite(episodes, true));
        if (show.IsWatched)
            menu.Item(Glyphs.Watched, "Mark series as unwatched", () => SetWatched(episodes, false));
        else
            menu.Item(Glyphs.Watched, "Mark series as watched", () => SetWatched(episodes, true));
        menu.Separator();
        menu.Item(Glyphs.Download, n == 1 ? "Download episode" : $"Download all {n} episodes", () => _ = DownloadAsync(episodes));
        menu.Separator();
        menu.Item(Glyphs.Delete, n == 1 ? "Delete series (1 episode)" : $"Delete series ({n} episodes)",
            () => _ = DeleteAsync(episodes, permanent: false), danger: true);
        return menu.Build();
    }

    // ───────────────────────── Show page ─────────────────────────

    private void OpenSeries(SeriesCard show)
    {
        ClearSelection();
        _openSeries = show;
        _openSeason = show.NextUp.SeasonNumber;
        SeriesPage.Visibility = Visibility.Visible;
        SeriesScroll.ScrollToTop();
        UpdateSeriesPage();
        Focus();
    }

    private void CloseSeries()
    {
        if (_openSeries is null) return;
        ClearSelection();
        _openSeries = null;
        _hoverCard = null;
        SeriesPage.Visibility = Visibility.Collapsed;
        EpisodeList.ItemsSource = null;
        Focus();
    }

    /// <summary>Shows the open show's current state; closes the page if its last episode is gone.</summary>
    private void UpdateSeriesPage()
    {
        if (_openSeries is null) return;
        if (!_series.TryGetValue(_openSeries.Key, out var show))
        {
            CloseSeries();
            return;
        }
        _openSeries = show;
        var seasons = show.Seasons;
        if (!seasons.Contains(_openSeason)) _openSeason = show.NextUp.SeasonNumber;

        var next = show.NextUp;
        SeriesImage.ImageSource = show.Thumbnail;
        SeriesTitle.Text = show.Name;
        SeriesMeta.Text = show.MetaLine;
        SeriesStatus.Text = show.StatusLine;
        SeriesStatus.Visibility = show.HasStatus ? Visibility.Visible : Visibility.Collapsed;
        SeriesPlayText.Text = show.PlayLabel;
        SeriesRestartButton.Visibility = next.HasProgress ? Visibility.Visible : Visibility.Collapsed;

        SeasonTabs.Children.Clear();
        SeasonTabs.Visibility = seasons.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (seasons.Count > 1)
        {
            foreach (var season in seasons)
            {
                var tab = new Button
                {
                    Content = $"Season {season}",
                    Style = (Style)FindResource("SeasonTab"),
                    Tag = season == _openSeason ? "selected" : null,
                };
                tab.Click += (_, _) =>
                {
                    _openSeason = season;
                    UpdateSeriesPage();
                };
                SeasonTabs.Children.Add(tab);
            }
        }

        var episodes = show.Episodes.Where(e => e.SeasonNumber == _openSeason).ToList();
        SeasonHeader.Text = seasons.Count > 1
            ? $"Season {_openSeason}  ·  {(episodes.Count == 1 ? "1 episode" : $"{episodes.Count} episodes")}"
            : "Episodes";
        EpisodeList.ItemsSource = episodes;
    }

    private void OnSeriesPlay(object sender, RoutedEventArgs e)
    {
        if (_openSeries is null) return;
        var next = _openSeries.NextUp;
        Play(next, next.ResumePositionMs);
    }

    private void OnSeriesRestart(object sender, RoutedEventArgs e)
    {
        if (_openSeries is not null) Play(_openSeries.NextUp, 0);
    }

    private void OnSeriesBack(object sender, RoutedEventArgs e) => CloseSeries();

    /// <summary>The cards shown right now, in order (for Shift+click and Select all).</summary>
    private List<FileCard> VisibleCards() =>
        _openSeries is not null && EpisodeList.ItemsSource is IEnumerable<FileCard> episodes
            ? episodes.ToList()
            : _libraryItems.OfType<FileCard>().ToList();
}
