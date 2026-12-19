using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views;

// Shows (feature-roadmap.md, Phase 3, "Series view"): episodes of the same
// show are one card in the library, which opens the show's page with a tab
// per season and the episode list. Grouping is automatic, from the names
// (TitleParser). Files whose names don't say it can be put into a show by
// hand (PLAN.md, "Series"); that is saved on the server for every device.
public partial class LibraryView
{
    private const int MaxSeriesName = 200;
    private readonly Dictionary<string, SeriesCard> _series = new(StringComparer.Ordinal);
    private SeriesCard? _openSeries;
    private int _openSeason;
    private double _savedSeriesScrollOffset;
    /// <summary>After "Rename series", the open show's page follows it to its new name.</summary>
    private string? _followSeriesKey;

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
        menu.Item(Glyphs.Rename, "Rename series…", () => _ = RenameSeriesAsync(show));
        menu.Item(Glyphs.Close, "Ungroup (show as separate videos)", () => _ = UngroupSeriesAsync(show));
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
        if (!_series.TryGetValue(_openSeries.Key, out var show)
            && !(_followSeriesKey is not null && _series.TryGetValue(_followSeriesKey, out show)))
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

    // ───────────────────────── Series set by hand (PLAN.md, "Series") ─────────────────────────

    /// <summary>One video: "Add to a series…" / "Edit episode info…".</summary>
    private async Task EditEpisodeAsync(FileCard card)
    {
        var name = card.IsEpisode ? card.SeriesName : card.Title;
        var seasonText = card.IsEpisode ? card.Season?.ToString(CultureInfo.InvariantCulture) ?? "" : "1";
        var episodeText = (card.IsEpisode && card.EpisodeNumber > 0
            ? card.EpisodeNumber
            : NextFreeEpisode(name, card.IsEpisode ? card.SeasonNumber : 1, [card])).ToString(CultureInfo.InvariantCulture);
        DialogButton[] extra = card.IsSeriesSetByHand ? [new DialogButton("Back to automatic", "auto")] : [];

        var result = await _dialogs.FormAsync(card.IsEpisode ? "Edit episode info" : "Add to a series",
            $"Groups the video into a show in the library, on every device. The file keeps its name:\n{card.File.OriginalName}",
            [new FormField("Series name", name), new FormField("Season (optional)", seasonText, Row: 1),
                new FormField("Episode", episodeText, Row: 1)],
            "Save", v => ValidateSeries(v[0], v[1], v[2], episodeRequired: true), extra);
        if (result is null) return;

        var item = result.Button == "auto"
            ? new SeriesAssignment(card.File.Id, null, null, null)
            : new SeriesAssignment(card.File.Id, result.Values[0], ParseNumber(result.Values[1]), ParseNumber(result.Values[2]));
        await ApplySeriesAsync([item], [SeriesAssignment.Current(card.File)], () => result.Button == "auto"
            ? card.IsEpisode ? $"Back to automatic: {card.DisplayTitle}" : "Back to automatic: not in a series"
            : $"Saved as {card.DisplayTitle}");
    }

    /// <summary>
    /// Several videos into one show. Episode numbers come from the names;
    /// videos without one are numbered in name order, after the numbers
    /// already used in that season of the show.
    /// </summary>
    private async Task GroupAsSeriesAsync(IReadOnlyList<FileCard> cards)
    {
        var videos = cards.Where(c => c.File.IsVideo)
            .OrderBy(c => c.File.OriginalName, Comparer<string>.Create(CompareNatural))
            .ToList();
        if (videos.Count == 0)
        {
            _toasts.Show("Only videos can be grouped into a series.", Glyphs.Info);
            return;
        }
        var detected = videos.Where(c => c.IsEpisode).ToList();
        var name = detected.GroupBy(c => c.SeriesName).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key
                   ?? videos[0].Title;
        var seasons = detected.Select(c => c.SeasonNumber).Distinct().ToList();
        var seasonText = seasons.Count > 1 ? "" : (seasons.Count == 1 ? seasons[0] : 1).ToString(CultureInfo.InvariantCulture);

        var result = await _dialogs.FormAsync(videos.Count == 1 ? "Group as a series" : $"Group {videos.Count} videos as a series",
            "Shown as one show in the library, on every device. Episode numbers come from the file names; " +
            "videos without one are numbered in name order. Leave Season empty to keep each video's own season.",
            [new FormField("Series name", name), new FormField("Season (optional)", seasonText)],
            "Group", v => ValidateSeries(v[0], v[1], "", episodeRequired: false));
        if (result is null) return;

        var showName = result.Values[0];
        var season = ParseNumber(result.Values[1]);
        var key = TitleParser.SeriesKey(showName);
        var selected = videos.ToHashSet();
        var taken = _series.TryGetValue(key, out var existing)
            ? existing.Episodes.Where(e => !selected.Contains(e)).Select(e => (e.SeasonNumber, e.EpisodeNumber)).ToHashSet()
            : [];

        var planned = videos.Select(c => (Card: c, Season: season ?? c.Season,
            Episode: c.IsEpisode && c.EpisodeNumber > 0 ? c.EpisodeNumber : (int?)null)).ToList();
        foreach (var p in planned.Where(p => p.Episode is not null)) taken.Add((p.Season ?? 1, p.Episode!.Value));
        var items = new List<SeriesAssignment>();
        foreach (var p in planned)
        {
            var episode = p.Episode;
            if (episode is null)
            {
                var next = 1;
                while (taken.Contains((p.Season ?? 1, next))) next++;
                taken.Add((p.Season ?? 1, next));
                episode = next;
            }
            items.Add(new SeriesAssignment(p.Card.File.Id, showName, p.Season, episode));
        }

        var before = videos.Select(c => SeriesAssignment.Current(c.File)).ToList();
        ClearSelection();
        await ApplySeriesAsync(items, before,
            () => videos.Count == 1 ? $"Added to \"{showName}\"" : $"Grouped {videos.Count} videos as \"{showName}\"");
    }

    private async Task RenameSeriesAsync(SeriesCard show)
    {
        var name = await _dialogs.PromptAsync("Rename series",
            "The new name is saved for every episode, with its season and episode number.",
            show.Name, "Save", t => t.Length > MaxSeriesName ? $"That name is too long (max {MaxSeriesName} characters)." : null);
        if (name is null || name == show.Name) return;
        var items = show.Episodes.Select(e => new SeriesAssignment(e.File.Id, name, e.Season, e.EpisodeNumber)).ToList();
        var before = show.Episodes.Select(e => SeriesAssignment.Current(e.File)).ToList();
        _followSeriesKey = TitleParser.SeriesKey(name);
        try
        {
            await ApplySeriesAsync(items, before, () => $"Renamed series to \"{name}\"");
        }
        finally
        {
            _followSeriesKey = null;
        }
    }

    private async Task UngroupSeriesAsync(SeriesCard show)
    {
        var episodes = show.Episodes.ToList();
        var items = episodes.Select(e => new SeriesAssignment(e.File.Id, "", null, null)).ToList();
        var before = episodes.Select(e => SeriesAssignment.Current(e.File)).ToList();
        await ApplySeriesAsync(items, before, () => $"Ungrouped \"{show.Name}\" into {episodes.Count} videos");
    }

    /// <summary>"Remove from series": the video shows on its own, even though its name reads as an episode.</summary>
    private async Task RemoveFromSeriesAsync(IReadOnlyList<FileCard> cards)
    {
        var episodes = cards.Where(c => c.IsEpisode).ToList();
        if (episodes.Count == 0) return;
        var items = episodes.Select(e => new SeriesAssignment(e.File.Id, "", null, null)).ToList();
        var before = episodes.Select(e => SeriesAssignment.Current(e.File)).ToList();
        var what = episodes.Count == 1 ? $"\"{episodes[0].DisplayTitle}\"" : $"{episodes.Count} videos";
        await ApplySeriesAsync(items, before, () => $"Removed {what} from the series");
    }

    /// <summary>Saves, then a toast with Undo (which puts back what each file had).</summary>
    private async Task ApplySeriesAsync(IReadOnlyCollection<SeriesAssignment> items,
        IReadOnlyCollection<SeriesAssignment> before, Func<string> message)
    {
        try
        {
            await _store.SetSeriesAsync(items);
            _toasts.Show(message(), Glyphs.TvShows, "Undo", () => _ = UndoSeriesAsync(before));
        }
        catch (Exception ex)
        {
            ShowFailure("save the series", ex);
        }
    }

    private async Task UndoSeriesAsync(IReadOnlyCollection<SeriesAssignment> before)
    {
        try
        {
            await _store.SetSeriesAsync(before);
            _toasts.Show("Undone", Glyphs.Restore);
        }
        catch (Exception ex)
        {
            ShowFailure("undo", ex);
        }
    }

    /// <summary>The number after the highest one used in that season of the show (1 for a new show).</summary>
    private int NextFreeEpisode(string seriesName, int season, IReadOnlyCollection<FileCard> exclude)
    {
        if (!_series.TryGetValue(TitleParser.SeriesKey(seriesName), out var show)) return 1;
        var used = show.Episodes.Where(e => e.SeasonNumber == season && !exclude.Contains(e)).Select(e => e.EpisodeNumber).ToList();
        return used.Count == 0 ? 1 : used.Max() + 1;
    }

    private static string? ValidateSeries(string name, string season, string episode, bool episodeRequired)
    {
        if (name.Length == 0) return "Enter the series name.";
        if (TitleParser.SeriesKey(name).Length == 0) return "The series name needs a letter or digit.";
        if (name.Length > MaxSeriesName) return $"That name is too long (max {MaxSeriesName} characters).";
        if (season.Length > 0 && ParseNumber(season) is not (>= 0 and <= 999)) return "Season must be a whole number from 0 to 999, or empty.";
        if (episode.Length == 0) return episodeRequired ? "Enter the episode number." : null;
        return ParseNumber(episode) is >= 0 and <= 9999 ? null : "Episode must be a whole number from 0 to 9999.";
    }

    private static int? ParseNumber(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>"Ep 2" before "Ep 10": digit runs compare as numbers.</summary>
    private static int CompareNatural(string? a, string? b)
    {
        var pa = Regex.Split(a ?? "", @"(\d+)");
        var pb = Regex.Split(b ?? "", @"(\d+)");
        for (var i = 0; i < Math.Min(pa.Length, pb.Length); i++)
        {
            int c;
            if (pa[i].Length > 0 && pb[i].Length > 0 && char.IsDigit(pa[i][0]) && char.IsDigit(pb[i][0]))
            {
                var x = pa[i].TrimStart('0');
                var y = pb[i].TrimStart('0');
                c = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
            }
            else
            {
                c = string.Compare(pa[i], pb[i], StringComparison.OrdinalIgnoreCase);
            }
            if (c != 0) return c;
        }
        return pa.Length.CompareTo(pb.Length);
    }
}
