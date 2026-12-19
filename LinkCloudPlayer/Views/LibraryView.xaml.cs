using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views;

/// <summary>
/// Home screen: hero, Continue Watching, My List, the library grid. Video actions
/// (menu, share, download, delete, rename, multi-select, panels) are in
/// LibraryView.Actions.cs.
/// </summary>
public partial class LibraryView : UserControl
{
    private readonly LibraryStore _store;
    private readonly ToastHost _toasts;
    private readonly DialogHost _dialogs;
    private readonly DownloadManager _downloads;
    private readonly StoryboardService _storyboards;
    /// <summary>What the library grid shows: <see cref="FileCard"/>s and <see cref="SeriesCard"/>s, newest first.</summary>
    private List<object> _libraryItems = [];
    private FileCard? _heroCard;
    private FileCard? _resumeCard;
    private bool _loadedOnce;
    private double _savedScrollOffset;

    /// <summary>(file, display title, start position in ms)</summary>
    public event Action<FileItem, string, long>? PlayRequested;
    public event Action? LoggedOut;

    public LibraryView(User user, LibraryStore store, ToastHost toasts, DialogHost dialogs, DownloadManager downloads,
        StoryboardService storyboards)
    {
        InitializeComponent();
        _store = store;
        _storyboards = storyboards;
        _toasts = toasts;
        _dialogs = dialogs;
        _downloads = downloads;
        UserEmailText.Text = user.Email;
        AvatarText.Text = user.Email.Length > 0 ? user.Email[..1].ToUpperInvariant() : "?";

        _store.Changed += RebuildSections;
        _store.CardUpdated += OnCardUpdated;
        _store.Changed += UpdateStoryboardButton;
        _store.FilesArrived += OnFilesArrived;
        _downloads.ItemChanged += OnDownloadChanged;
        UpdateDownloadsBadge();

        Loaded += async (_, _) =>
        {
            Focus();
            if (!_loadedOnce)
            {
                _loadedOnce = true;
                await RefreshAsync();
            }
        };
    }

    // ───────────────────────── Loading ─────────────────────────

    private async Task RefreshAsync()
    {
        HideError();
        ClearSelection();
        try
        {
            await _store.RefreshAsync(); // raises Changed -> RebuildSections
        }
        catch (Exception ex)
        {
            ShowError($"Could not load your library: {ex.Message}");
        }
    }

    private void OnCardUpdated(FileCard card)
    {
        if (ReferenceEquals(card, _heroCard)) ShowHero(card);
        if (card.IsEpisode && _series.TryGetValue(card.SeriesKey, out var show))
        {
            show.Refresh();
            if (ReferenceEquals(show, _openSeries)) UpdateSeriesPage();
        }
        RefreshDetailsIfShowing(card);
        UpdateStoryboardButton();
    }

    // New files arrived live from a download, HLS stream or upload (one toast per batch).
    private void OnFilesArrived(IReadOnlyList<FileCard> cards)
    {
        var message = cards.Count == 1 ? $"Added: {cards[0].DisplayTitle}" : $"{cards.Count} files added";
        _toasts.Show(message, Glyphs.Add);
    }

    /// <summary>Called by MainWindow when the user comes back from the player.</summary>
    public void OnReturnedFromPlayer()
    {
        _store.ReloadProgress(); // raises Changed -> RebuildSections
        // Restore the scroll position once layout has run again.
        Dispatcher.BeginInvoke(() =>
        {
            MainScroll.ScrollToVerticalOffset(_savedScrollOffset);
            SeriesScroll.ScrollToVerticalOffset(_savedSeriesScrollOffset);
            Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Called by MainWindow when the mini player closes: the library was on
    /// screen all along, so only the watch progress needs re-reading.
    /// </summary>
    public void OnPlayerProgressChanged() => _store.ReloadProgress();

    private void RebuildSections()
    {
        var searching = SearchBox.Text.Trim().Length > 0;

        var continueCards = _store.ContinueWatching.ToList();
        _continueCards = continueCards;
        ContinueSection.Visibility = !searching && continueCards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateContinueSection();

        var favoriteCards = _store.Favorites.ToList();
        FavoritesList.ItemsSource = favoriteCards;
        FavoritesSection.Visibility = !searching && favoriteCards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _heroCard = continueCards.FirstOrDefault() ?? _store.Cards.FirstOrDefault(c => c.File.IsVideo);
        if (!searching && _heroCard is not null) ShowHero(_heroCard);
        else Hero.Visibility = Visibility.Collapsed;

        // Leave room for the floating nav bar when there is no hero above.
        Sections.Margin = new Thickness(48, Hero.Visibility == Visibility.Visible ? 8 : 90, 30, 40);

        UpdateSeries();
        var query = SearchBox.Text.Trim();
        var items = new List<object>();
        var placed = new HashSet<string>();
        foreach (var card in _store.Cards) // newest first: a show sits where its newest episode would
        {
            if (card.IsEpisode && _series.TryGetValue(card.SeriesKey, out var show))
            {
                if (placed.Add(show.Key) && SeriesMatchesSearch(show, query)) items.Add(show);
            }
            else if (MatchesSearch(card, query))
            {
                items.Add(card);
            }
        }
        _libraryItems = items;
        LibraryList.ItemsSource = items;
        var visibleCount = items.Count;
        LibraryHeader.Text = searching ? $"Results for \"{SearchBox.Text.Trim()}\"" : "My Library";
        EmptyText.Text = searching ? "No titles match your search." : "Your library is empty. Files you download on the server will show up here.";
        EmptyText.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_openSeries is not null) UpdateSeriesPage();
        UpdateSelectionBar();
    }

    // ───────────────────────── Continue Watching (collapsible) ─────────────────────────

    // Tile is 340 wide + 14 right margin (ContinueCardTemplate).
    private const double ContinueTileWidth = 354;
    private const int ContinuePreviewRows = 2;
    private List<FileCard> _continueCards = [];
    private bool _continueShowAll;
    private int _continuePerRow;

    /// <summary>
    /// Header click folds the whole section (remembered). When open, only the first
    /// two rows show until "Show all" is clicked.
    /// </summary>
    private void UpdateContinueSection()
    {
        var collapsed = AppSettings.Current.ContinueWatchingCollapsed;
        var total = _continueCards.Count;

        ContinueCount.Text = total.ToString();
        ContinueChevron.Text = collapsed ? "" : ""; // down = open it, up = fold it
        ContinueBody.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        ContinueSection.Margin = new Thickness(0, 0, 0, collapsed ? 10 : 0);
        if (collapsed) return;

        _continuePerRow = Math.Max(1, (int)(Math.Max(0, Sections.ActualWidth) / ContinueTileWidth));
        var previewCount = _continuePerRow * ContinuePreviewRows;
        var limited = total > previewCount;

        ContinueList.ItemsSource = limited && !_continueShowAll ? _continueCards.Take(previewCount).ToList() : _continueCards;
        ContinueMoreButton.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
        ContinueMoreText.Text = _continueShowAll ? "Show less" : $"Show all ({total})";
        ContinueMoreChevron.Text = _continueShowAll ? "" : "";
    }

    private void OnContinueHeaderClick(object sender, RoutedEventArgs e)
    {
        var settings = AppSettings.Current;
        settings.ContinueWatchingCollapsed = !settings.ContinueWatchingCollapsed;
        settings.Save();
        UpdateContinueSection();
    }

    private void OnContinueMoreClick(object sender, RoutedEventArgs e)
    {
        _continueShowAll = !_continueShowAll;
        UpdateContinueSection();
        // "Show less" from far down the list: bring the shrunk section back into view.
        if (!_continueShowAll)
            Dispatcher.BeginInvoke(() => ContinueSection.BringIntoView(),
                System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // Window resized: tiles per row changed, so the 2-row preview holds a different count.
    private void OnContinueSectionSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var perRow = Math.Max(1, (int)(Sections.ActualWidth / ContinueTileWidth));
        if (perRow != _continuePerRow) UpdateContinueSection();
    }

    private void ShowHero(FileCard card)
    {
        Hero.Visibility = Visibility.Visible;
        HeroImage.ImageSource = card.Thumbnail;
        HeroTitle.Text = card.IsEpisode ? card.DisplayTitle : card.Title;
        HeroMeta.Text = card.MetaLine;
        HeroLanguages.Text = card.HasLanguages ? "Audio: " + card.LanguagesLabel : "";
        HeroLanguages.Visibility = card.HasLanguages ? Visibility.Visible : Visibility.Collapsed;

        var resumable = card.HasProgress;
        HeroBadge.Text = resumable ? "CONTINUE WATCHING" : "RECENTLY ADDED";
        HeroPlayText.Text = resumable ? "Resume" : "Play";
        HeroRestartButton.Visibility = resumable ? Visibility.Visible : Visibility.Collapsed;
        HeroProgress.Visibility = resumable ? Visibility.Visible : Visibility.Collapsed;
        if (resumable)
        {
            HeroProgressDone.Width = card.ProgressDone;
            HeroProgressLeft.Width = card.ProgressLeft;
            HeroRemaining.Text = card.RemainingLabel;
        }
    }

    // ───────────────────────── Search ─────────────────────────

    private static bool MatchesSearch(FileCard c, string query)
    {
        if (query.Length == 0) return true;
        return c.File.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || c.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (c.IsEpisode && (c.SeriesName.Contains(query, StringComparison.OrdinalIgnoreCase)
                                   || (c.EpisodeTitle?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)))
               || c.Languages.Any(l => l.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SeriesMatchesSearch(SeriesCard show, string query) =>
        query.Length == 0
        || show.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || show.Episodes.Any(e => MatchesSearch(e, query));

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RebuildSections();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SearchBox.Text.Length > 0) SearchBox.Clear();
            else Focus();
            e.Handled = true;
        }
    }

    // ───────────────────────── Playing ─────────────────────────

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FileCard card) return;
        Focus();

        // Multi-select: Ctrl+click toggles, Shift+click selects a range, and
        // while anything is selected a plain click toggles too.
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 || (IsSelecting && Keyboard.Modifiers == ModifierKeys.None))
        {
            ToggleSelected(card);
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            SelectRange(card);
            return;
        }

        Open(card);
    }

    /// <summary>Plays the card, offering to resume if it was watched part-way.</summary>
    private void Open(FileCard card)
    {
        if (!card.IsPlayable)
        {
            ShowError($"\"{card.File.OriginalName}\" doesn't look like a playable video/audio file.");
            return;
        }
        if (card.HasProgress) ShowResumePrompt(card);
        else Play(card, 0);
    }

    private void Play(FileCard card, long startMs)
    {
        HideError();
        SidePanelHost.Close();
        _savedScrollOffset = MainScroll.VerticalOffset;
        _savedSeriesScrollOffset = SeriesScroll.VerticalOffset;
        PlayRequested?.Invoke(card.File, card.DisplayTitle, startMs);
    }

    private void OnHeroPlay(object sender, RoutedEventArgs e)
    {
        if (_heroCard is not null) Play(_heroCard, _heroCard.ResumePositionMs);
    }

    private void OnHeroRestart(object sender, RoutedEventArgs e)
    {
        if (_heroCard is not null) Play(_heroCard, 0);
    }

    // ───────────────────────── Resume prompt ─────────────────────────

    private void ShowResumePrompt(FileCard card)
    {
        _resumeCard = card;
        ResumeImage.ImageSource = card.Thumbnail;
        ResumeTitle.Text = card.DisplayTitle;
        ResumeMeta.Text = card.RemainingLabel.Length > 0 ? $"{card.MetaLine}  ·  {card.RemainingLabel}" : card.MetaLine;
        ResumeButtonText.Text = card.ResumeLabel;
        ResumeOverlay.Visibility = Visibility.Visible;
    }

    private void HideResumePrompt()
    {
        ResumeOverlay.Visibility = Visibility.Collapsed;
        _resumeCard = null;
    }

    private void OnResumeContinue(object sender, RoutedEventArgs e)
    {
        var card = _resumeCard;
        HideResumePrompt();
        if (card is not null) Play(card, card.ResumePositionMs);
    }

    private void OnResumeRestart(object sender, RoutedEventArgs e)
    {
        var card = _resumeCard;
        HideResumePrompt();
        if (card is not null) Play(card, 0);
    }

    private void OnResumeOverlayBackgroundClick(object sender, MouseButtonEventArgs e) => HideResumePrompt();
    private void OnResumeDialogClick(object sender, MouseButtonEventArgs e) => e.Handled = true; // don't close when clicking inside

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ResumeOverlay.Visibility == Visibility.Visible)
        {
            HideResumePrompt();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _openSeries is not null && !IsSelecting && !SidePanelHost.IsOpen)
        {
            CloseSeries();
            e.Handled = true;
        }
        else if (HandleShortcut(e))
        {
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    // ───────────────────────── Chrome ─────────────────────────

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        NavBackground.Opacity = Math.Clamp(MainScroll.VerticalOffset / 200.0, 0, 1);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        _store.Changed -= RebuildSections;
        _store.CardUpdated -= OnCardUpdated;
        _store.FilesArrived -= OnFilesArrived;
        _downloads.ItemChanged -= OnDownloadChanged;
        LoggedOut?.Invoke();
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void HideError() => StatusText.Visibility = Visibility.Collapsed;
}
