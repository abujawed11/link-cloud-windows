using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views;

public partial class LibraryView : UserControl
{
    private readonly LibraryStore _store;
    private readonly ToastHost _toasts;
    private readonly DialogHost _dialogs;
    private readonly ICollectionView _libraryView;
    private FileCard? _heroCard;
    private FileCard? _resumeCard;
    private bool _loadedOnce;
    private double _savedScrollOffset;

    /// <summary>(file, display title, start position in ms)</summary>
    public event Action<FileItem, string, long>? PlayRequested;
    public event Action? LoggedOut;

    public LibraryView(User user, LibraryStore store, ToastHost toasts, DialogHost dialogs)
    {
        InitializeComponent();
        _store = store;
        _toasts = toasts;
        _dialogs = dialogs;
        UserEmailText.Text = user.Email;
        AvatarText.Text = user.Email.Length > 0 ? user.Email[..1].ToUpperInvariant() : "?";

        _libraryView = new CollectionViewSource { Source = _store.Cards }.View;
        _libraryView.Filter = MatchesSearch;
        LibraryList.ItemsSource = _libraryView;

        _store.Changed += RebuildSections;
        _store.CardUpdated += OnCardUpdated;

        Loaded += async (_, _) =>
        {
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
    }

    /// <summary>Called by MainWindow when the user comes back from the player.</summary>
    public void OnReturnedFromPlayer()
    {
        _store.ReloadProgress(); // raises Changed -> RebuildSections
        // Restore the scroll position once layout has run again.
        Dispatcher.BeginInvoke(() => MainScroll.ScrollToVerticalOffset(_savedScrollOffset),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RebuildSections()
    {
        var searching = SearchBox.Text.Trim().Length > 0;

        var continueCards = _store.ContinueWatching.ToList();
        ContinueList.ItemsSource = continueCards;
        ContinueSection.Visibility = !searching && continueCards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _heroCard = continueCards.FirstOrDefault() ?? _store.Cards.FirstOrDefault(c => c.File.IsVideo);
        if (!searching && _heroCard is not null) ShowHero(_heroCard);
        else Hero.Visibility = Visibility.Collapsed;

        // Leave room for the floating nav bar when there is no hero above.
        Sections.Margin = new Thickness(48, Hero.Visibility == Visibility.Visible ? 8 : 90, 30, 40);

        _libraryView.Refresh();
        var visibleCount = _libraryView.Cast<object>().Count();
        LibraryHeader.Text = searching ? $"Results for \"{SearchBox.Text.Trim()}\"" : "My Library";
        EmptyText.Text = searching ? "No titles match your search." : "Your library is empty. Files you download on the server will show up here.";
        EmptyText.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowHero(FileCard card)
    {
        Hero.Visibility = Visibility.Visible;
        HeroImage.ImageSource = card.Thumbnail;
        HeroTitle.Text = card.Title;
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

    private bool MatchesSearch(object obj)
    {
        if (obj is not FileCard c) return false;
        var query = SearchBox.Text.Trim();
        if (query.Length == 0) return true;
        return c.File.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || c.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
               || c.Languages.Any(l => l.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RebuildSections();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) SearchBox.Clear();
    }

    // ───────────────────────── Playing ─────────────────────────

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FileCard card) return;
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
        _savedScrollOffset = MainScroll.VerticalOffset;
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

    // ───────────────────────── Card menu ─────────────────────────
    // Right-click and the hover "⋯" button open the same menu.

    private void OnCardRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FileCard card) return;
        e.Handled = true;
        MenuBuilder.OpenAtPointer(BuildCardMenu(card), fe);
    }

    private void OnCardMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FileCard card) return;
        e.Handled = true; // don't also count as a click on the card
        MenuBuilder.OpenBelow(BuildCardMenu(card), fe);
    }

    // Order follows feature-roadmap.md (Phase 1); items appear as their phases ship.
    private ContextMenu BuildCardMenu(FileCard card)
    {
        var menu = new MenuBuilder();
        if (card.IsPlayable)
        {
            if (card.HasProgress)
            {
                menu.Item(Glyphs.Play, card.ResumeLabel, () => Play(card, card.ResumePositionMs));
                menu.Item(Glyphs.PlayFromStart, "Play from beginning", () => Play(card, 0));
            }
            else
            {
                menu.Item(Glyphs.Play, "Play", () => Play(card, 0));
            }
        }
        menu.Separator();
        if (card.HasProgress)
            menu.Item(Glyphs.Close, "Remove from Continue Watching", () => RemoveFromContinueWatching(card));
#if DEBUG
        menu.Separator();
        menu.Submenu(Glyphs.Settings, "Developer", sub => sub
            .Item(Glyphs.Info, "Test toast", ShowTestToast)
            .Item(Glyphs.Download, "Test progress toast", ShowTestProgressToast)
            .Item(Glyphs.Info, "Test dialog", () => _ = ShowTestDialogAsync(card))
            .Item(Glyphs.Rename, "Test prompt", () => _ = ShowTestPromptAsync(card))
            .Item(Glyphs.Delete, "Test danger item", ShowTestToast, "Del", danger: true));
#endif
        return menu.Build();
    }

    private void RemoveFromContinueWatching(FileCard card)
    {
        var removed = _store.RemoveProgress(card);
        if (removed is null) return;
        _toasts.Show($"Removed \"{card.DisplayTitle}\" from Continue Watching", Glyphs.Check, "Undo",
            () => _store.RestoreProgress(card, removed));
    }

#if DEBUG
    // Phase 0 check: "a test toast and dialog render correctly". Debug builds only.

    private void ShowTestToast() =>
        _toasts.Show("Link copied to clipboard", Glyphs.Link);

    private void ShowTestProgressToast()
    {
        var toast = _toasts.Show("Downloading… 0%", Glyphs.Download, duration: Timeout.InfiniteTimeSpan);
        toast.Progress = 0;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        timer.Tick += (_, _) =>
        {
            if (toast.IsClosed) { timer.Stop(); return; }
            var p = Math.Min(1, (toast.Progress ?? 0) + 0.02);
            toast.Progress = p;
            toast.Message = $"Downloading… {p:P0}";
            if (p >= 1)
            {
                timer.Stop();
                toast.Message = "Download complete";
                toast.Progress = null;
                toast.CloseAfter(ToastHost.DefaultDuration);
            }
        };
        timer.Start();
    }

    private async Task ShowTestDialogAsync(FileCard card)
    {
        var ok = await _dialogs.ConfirmAsync(
            $"Delete \"{card.DisplayTitle}\"?",
            $"{card.File.SizeLabel}. Moves to Trash. Permanently deleted after 30 days. (Test only — nothing is deleted.)",
            "Move to Trash", danger: true, image: card.Thumbnail);
        _toasts.Show(ok ? "Confirmed (test)" : "Cancelled (test)", Glyphs.Info);
    }

    private async Task ShowTestPromptAsync(FileCard card)
    {
        var name = await _dialogs.PromptAsync("Rename", "Shown in the library and used for downloads. (Test only.)",
            card.DisplayTitle, validate: t => t.Length > 200 ? "That name is too long." : null);
        if (name is not null) _toasts.Show($"New name would be \"{name}\" (test)", Glyphs.Rename);
    }
#endif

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
        LoggedOut?.Invoke();
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void HideError() => StatusText.Visibility = Visibility.Collapsed;
}
