using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;
using LinkCloudPlayer.Views.Panels;

namespace LinkCloudPlayer.Views;

// Video actions (feature-roadmap.md, Phase 1): the card menu, share links,
// Download to PC, Delete/Trash, Rename, Details, multi-select and shortcuts.
public partial class LibraryView
{
    private const long Hours24 = 24 * 3600;
    private const long Days7 = 7 * 24 * 3600;
    private const long Days30 = 30 * 24 * 3600;
    private const int MaxNameLength = 200;

    private FileCard? _hoverCard;
    private FileCard? _selectionAnchor;

    public static readonly DependencyProperty IsSelectingProperty = DependencyProperty.Register(
        nameof(IsSelecting), typeof(bool), typeof(LibraryView), new PropertyMetadata(false));

    /// <summary>True while anything is selected: every card shows its tick, and a click toggles.</summary>
    public bool IsSelecting
    {
        get => (bool)GetValue(IsSelectingProperty);
        private set => SetValue(IsSelectingProperty, value);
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

    private ContextMenu BuildCardMenu(FileCard card)
    {
        var selected = SelectedCards();
        if (card.IsSelected && selected.Count > 1) return BuildSelectionMenu(selected);

        // Holding Shift while opening the menu offers "Delete permanently", like Shift+Delete.
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var settings = AppSettings.Current;
        var menu = new MenuBuilder();

        // Order follows feature-roadmap.md, Phase 1. Playlist and collection
        // items join here with Phase 4.
        if (card.IsPlayable)
        {
            if (card.HasProgress)
            {
                menu.Item(Glyphs.Play, card.ResumeLabel, () => Play(card, card.ResumePositionMs), "Enter");
                menu.Item(Glyphs.PlayFromStart, "Play from beginning", () => Play(card, 0));
                menu.Item(Glyphs.Close, "Remove from Continue Watching", () => RemoveFromContinueWatching(card));
            }
            else
            {
                menu.Item(Glyphs.Play, "Play", () => Play(card, 0), "Enter");
            }
        }
        // An episode seen outside its show (Continue Watching, My List): a way to the show.
        if (card.IsEpisode && _openSeries is null && _series.TryGetValue(card.SeriesKey, out var show))
            menu.Item(Glyphs.TvShows, $"Go to {show.Name}", () => OpenSeries(show));
        menu.Separator();
        if (card.IsFavorite)
            menu.Item(Glyphs.FavoriteFilled, "Remove from My List", () => SetFavorite([card], false));
        else
            menu.Item(Glyphs.Favorite, "Add to My List", () => SetFavorite([card], true));
        if (card.IsPlayable)
        {
            if (card.IsWatched)
                menu.Item(Glyphs.Watched, "Mark as unwatched", () => SetWatched([card], false));
            else
                menu.Item(Glyphs.Watched, "Mark as watched", () => SetWatched([card], true));
        }
        menu.Separator();
        if (card.File.IsVideo)
        {
            if (card.IsEpisode)
            {
                menu.Item(Glyphs.TvShows, "Edit episode info…", () => _ = EditEpisodeAsync(card));
                menu.Item(Glyphs.Close, "Remove from series", () => _ = RemoveFromSeriesAsync([card]));
            }
            else
            {
                menu.Item(Glyphs.TvShows, "Add to a series…", () => _ = EditEpisodeAsync(card));
            }
            menu.Separator();
        }
        menu.Submenu(Glyphs.Link, "Copy share link", sub => sub
                .Item(Glyphs.Link, "Works for 24 hours", () => _ = CopyShareLinkAsync(card, Hours24, downloadLink: false))
                .Item(Glyphs.Link, "Works for 7 days", () => _ = CopyShareLinkAsync(card, Days7, downloadLink: false), "Ctrl+C")
                .Item(Glyphs.Link, "Works for 30 days", () => _ = CopyShareLinkAsync(card, Days30, downloadLink: false))
                .Item(Glyphs.Link, "Custom…", () => _ = CopyCustomShareLinkAsync(card))
                .Separator()
                .Toggle("Allow download", settings.ShareAllowDownload, on =>
                {
                    settings.ShareAllowDownload = on;
                    settings.Save();
                })
                .Separator()
                .Item(Glyphs.Download, "Copy download link (7 days)", () => _ = CopyShareLinkAsync(card, Days7, downloadLink: true)),
            onHeaderClick: () => _ = CopyShareLinkAsync(card, Days7, downloadLink: false));
        menu.Item(Glyphs.Download, "Download to PC", () => _ = DownloadAsync([card]));
        if (card.File.IsVideo) AddStoryboardItem(menu, card);
        if (card.IsPlayable) AddMediaInfoItem(menu, card);
        menu.Separator();
        menu.Item(Glyphs.Info, "Details", () => ShowDetails(card));
        menu.Item(Glyphs.Rename, "Rename", () => _ = RenameAsync(card));
        menu.Separator();
        menu.Item(Glyphs.Delete, "Delete", () => _ = DeleteAsync([card], permanent: false), "Del", danger: true);
        if (shift)
            menu.Item(Glyphs.Delete, "Delete permanently", () => _ = DeleteAsync([card], permanent: true), "Shift+Del", danger: true);
        return menu.Build();
    }

    private ContextMenu BuildSelectionMenu(List<FileCard> selected)
    {
        var n = selected.Count;
        var allFavorite = selected.All(c => c.IsFavorite);
        var allWatched = selected.All(c => c.IsWatched);
        return new MenuBuilder()
            .Item(allFavorite ? Glyphs.FavoriteFilled : Glyphs.Favorite,
                allFavorite ? $"Remove {n} from My List" : $"Add {n} to My List",
                () => SetFavorite(selected, !allFavorite))
            .Item(Glyphs.Watched, allWatched ? $"Mark {n} as unwatched" : $"Mark {n} as watched",
                () => SetWatched(selected, !allWatched))
            .Separator()
            .Item(Glyphs.TvShows, $"Group {n} as a series…", () => _ = GroupAsSeriesAsync(selected))
            .Separator()
            .Item(Glyphs.Download, $"Download {n} files", () => _ = DownloadAsync(selected))
            .Separator()
            .Item(Glyphs.Check, "Select all", SelectAll, "Ctrl+A")
            .Item(Glyphs.Close, "Clear selection", ClearSelection, "Esc")
            .Separator()
            .Item(Glyphs.Delete, $"Delete {n} files", () => _ = DeleteAsync(selected, permanent: false), "Del", danger: true)
            .Build();
    }

    private void RemoveFromContinueWatching(FileCard card)
    {
        var removed = _store.RemoveProgress(card);
        if (removed is null) return;
        _toasts.Show($"Removed \"{card.DisplayTitle}\" from Continue Watching", Glyphs.Check, "Undo",
            () => _store.RestoreProgress(card, removed));
    }

    // ───────────────────────── Watched / My List (Phase 2) ─────────────────────────
    // Applied locally at once; ProgressSync sends them to the server (and
    // keeps them queued while it is unreachable).

    private void SetWatched(IReadOnlyList<FileCard> cards, bool watched)
    {
        // Marking either way clears the resume point, so remember it for Undo.
        var before = cards.Select(c => (Card: c, c.IsWatched, c.Progress)).ToList();
        _store.SetWatched(cards, watched);
        var what = cards.Count == 1 ? $"\"{cards[0].DisplayTitle}\"" : $"{cards.Count} files";
        _toasts.Show(watched ? $"Marked {what} as watched" : $"Marked {what} as unwatched", Glyphs.Watched, "Undo", () =>
        {
            foreach (var group in before.GroupBy(b => b.IsWatched))
                _store.SetWatched(group.Select(b => b.Card).ToList(), group.Key);
            foreach (var b in before.Where(b => b.Progress is not null))
                _store.RestoreProgress(b.Card, b.Progress!);
        });
    }

    private void SetFavorite(IReadOnlyList<FileCard> cards, bool favorite)
    {
        var changed = cards.Where(c => c.IsFavorite != favorite).ToList();
        if (changed.Count == 0) return;
        _store.SetFavorite(changed, favorite);
        var what = changed.Count == 1 ? $"\"{changed[0].DisplayTitle}\"" : $"{changed.Count} files";
        _toasts.Show(favorite ? $"Added {what} to My List" : $"Removed {what} from My List",
            favorite ? Glyphs.FavoriteFilled : Glyphs.Favorite, "Undo", () => _store.SetFavorite(changed, !favorite));
    }

    // ───────────────────────── Share links ─────────────────────────

    /// <summary>Creates a link and copies it. A download link always allows downloading.</summary>
    private async Task CopyShareLinkAsync(FileCard card, long seconds, bool downloadLink)
    {
        var allowDownload = downloadLink || AppSettings.Current.ShareAllowDownload;
        try
        {
            var link = await _store.Api.CreateShareAsync(card.File.Id, seconds, allowDownload);
            var url = downloadLink ? link.DownloadUrl : link.Url;
            if (string.IsNullOrEmpty(url)) throw new ApiException("The server didn't return a link.");
            if (!ClipboardHelper.TrySetText(url))
            {
                _toasts.Show("Couldn't copy to the clipboard — another app is using it. Try again.", Glyphs.Info);
                return;
            }
            var what = downloadLink ? "Download link" : "Share link";
            var extra = !downloadLink && !allowDownload ? ", stream only" : "";
            _toasts.Show($"{what} copied — works for {DescribeDuration(seconds)}{extra}", Glyphs.Link);
            if (SidePanelHost.CurrentContent is DetailsPanel details && details.Card == card)
                await details.LoadSharesAsync();
        }
        catch (Exception ex)
        {
            ShowFailure("create a share link", ex);
        }
    }

    private async Task CopyCustomShareLinkAsync(FileCard card)
    {
        var text = await _dialogs.PromptAsync("Custom link expiry",
            "How long should the link work? For example “3d” for 3 days, “12h” for 12 hours or “2w” for 2 weeks (up to a year).",
            "3d", "Copy link",
            t => ParseExpiry(t) is null ? "Enter a number with h, d or w, between 1 hour and 365 days." : null);
        if (text is not null && ParseExpiry(text) is long seconds)
            await CopyShareLinkAsync(card, seconds, downloadLink: false);
    }

    private static long? ParseExpiry(string text)
    {
        var m = Regex.Match(text.Trim().ToLowerInvariant(), @"^(\d+(?:\.\d+)?)\s*(h|hrs?|hours?|d|days?|w|weeks?)?$");
        if (!m.Success || !double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var value))
            return null;
        var unit = m.Groups[2].Value;
        var seconds = unit.StartsWith('h') ? value * 3600 : unit.StartsWith('w') ? value * 7 * 86400 : value * 86400;
        return seconds is >= 3600 and <= 365 * 86400 ? (long)seconds : null;
    }

    private static string DescribeDuration(long seconds)
    {
        if (seconds % 86400 == 0)
        {
            var days = seconds / 86400;
            if (days == 1) return "24 hours";
            if (days % 7 == 0 && days > 7 && days < 30) return $"{days / 7} weeks";
            return $"{days} days";
        }
        var hours = Math.Max(1, (long)Math.Round(seconds / 3600.0));
        return hours == 1 ? "1 hour" : $"{hours} hours";
    }

    // ───────────────────────── Download to PC ─────────────────────────

    private async Task DownloadAsync(IReadOnlyList<FileCard> cards)
    {
        if (cards.Count == 0) return;
        var settings = AppSettings.Current;

        if (cards.Count == 1)
        {
            var file = cards[0].File;
            var name = file.DownloadFileName;
            var ext = Path.GetExtension(name);
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Download to PC",
                FileName = name,
                InitialDirectory = settings.DownloadFolder,
                Filter = ext.Length > 0 ? $"{ext.TrimStart('.').ToUpperInvariant()} file (*{ext})|*{ext}|All files (*.*)|*.*" : "All files (*.*)|*.*",
                DefaultExt = ext,
                AddExtension = ext.Length > 0,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            Remember(Path.GetDirectoryName(dialog.FileName));
            var item = _downloads.Enqueue(file, dialog.FileName);
            TrackWithToast(item);
            return;
        }

        var folderDialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Download {cards.Count} files to…",
            InitialDirectory = settings.DownloadFolder,
        };
        if (folderDialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var folder = folderDialog.FolderName;
        Remember(folder);
        foreach (var card in cards)
            _downloads.Enqueue(card.File, _downloads.UniquePath(folder, card.File.DownloadFileName));
        _toasts.Show($"Downloading {cards.Count} files to {Path.GetFileName(folder.TrimEnd('\\'))}", Glyphs.Download,
            "Show", ShowDownloads);
        ClearSelection();
        await Task.CompletedTask;

        static void Remember(string? folder)
        {
            if (string.IsNullOrEmpty(folder)) return;
            AppSettings.Current.LastDownloadFolder = folder;
            AppSettings.Current.Save();
        }
    }

    /// <summary>A progress toast for one download, replaced by "Downloaded — Show in folder" or a failure with Retry.</summary>
    private void TrackWithToast(DownloadItem item)
    {
        var toast = _toasts.Show($"Downloading {item.FileName}", Glyphs.Download, "Show", ShowDownloads,
            Timeout.InfiniteTimeSpan);
        toast.Progress = double.NaN;

        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (item.Status)
            {
                case DownloadStatus.Queued:
                case DownloadStatus.Downloading:
                case DownloadStatus.Reconnecting:
                    if (toast.IsClosed) return;
                    toast.Progress = item.Total is > 0 ? item.Fraction : double.NaN;
                    toast.Message = item.Status == DownloadStatus.Reconnecting
                        ? $"Connection lost — retrying {item.FileName}…"
                        : item.Total is > 0 ? $"Downloading {item.FileName} — {item.Fraction:P0}" : $"Downloading {item.FileName}";
                    break;
                case DownloadStatus.Completed:
                    item.PropertyChanged -= OnChanged;
                    toast.Close();
                    _toasts.Show($"Downloaded {item.FileName}", Glyphs.Check, "Show in folder",
                        () => DownloadsPanel.ShowInFolder(item.TargetPath), TimeSpan.FromSeconds(8));
                    break;
                case DownloadStatus.Failed:
                    item.PropertyChanged -= OnChanged;
                    toast.Close();
                    _toasts.Show($"Download failed: {item.Error}", Glyphs.Info, "Retry", () =>
                    {
                        _downloads.Retry(item);
                        TrackWithToast(item);
                    }, TimeSpan.FromSeconds(10));
                    break;
                case DownloadStatus.Cancelled:
                    item.PropertyChanged -= OnChanged;
                    toast.Close();
                    break;
            }
        }

        item.PropertyChanged += OnChanged;
    }

    private void OnDownloadChanged(DownloadItem? item) => UpdateDownloadsBadge();

    private void UpdateDownloadsBadge()
    {
        var active = _downloads.ActiveCount;
        DownloadsBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadsBadgeText.Text = active.ToString();
    }

    // ───────────────────────── Delete / Trash ─────────────────────────

    private async Task DeleteAsync(IReadOnlyList<FileCard> cards, bool permanent)
    {
        if (cards.Count == 0) return;
        var single = cards.Count == 1 ? cards[0] : null;
        var size = DownloadItem.FormatBytes(cards.Sum(c => c.File.SizeBytes));
        var what = single is not null ? $"\"{single.DisplayTitle}\"" : $"{cards.Count} files";

        bool ok = permanent
            ? await _dialogs.ConfirmAsync($"Delete {what} permanently?",
                $"{size}. This skips the Trash and can't be undone.", "Delete permanently", danger: true,
                image: single?.Thumbnail)
            : await _dialogs.ConfirmAsync($"Move {what} to the Trash?",
                $"{size}. Moves to Trash. Permanently deleted after 30 days.", "Move to Trash", danger: true,
                image: single?.Thumbnail);
        if (!ok) return;

        try
        {
            if (permanent)
            {
                await _store.DeletePermanentlyAsync(cards);
                _toasts.Show($"Deleted {what}", Glyphs.Delete);
            }
            else
            {
                var trashed = await _store.TrashAsync(cards);
                if (trashed.Count == 0) return;
                var ids = trashed.Select(c => c.File.Id).ToList();
                var label = trashed.Count == 1 ? $"\"{trashed[0].DisplayTitle}\"" : $"{trashed.Count} files";
                _toasts.Show($"Moved {label} to Trash", Glyphs.Delete, "Undo", () => _ = UndoTrashAsync(ids),
                    TimeSpan.FromSeconds(8));
            }
            CloseDetailsIfShowingAny(cards);
            UpdateSelectionBar();
        }
        catch (Exception ex)
        {
            ShowFailure("delete", ex);
        }
    }

    private async Task UndoTrashAsync(List<int> ids)
    {
        try
        {
            await _store.RestoreAsync(ids);
            _toasts.Show(ids.Count == 1 ? "Restored" : $"Restored {ids.Count} files", Glyphs.Restore);
        }
        catch (Exception ex)
        {
            ShowFailure("restore", ex);
        }
    }

    private void OnTrashClick(object sender, RoutedEventArgs e)
    {
        if (SidePanelHost.CurrentContent is TrashPanel)
        {
            SidePanelHost.Close();
            return;
        }
        var panel = new TrashPanel(_store, _store.ThumbnailFor, _dialogs, _toasts);
        var empty = new Button { Content = "Empty Trash", Style = (Style)FindResource("PanelDangerButton"), Margin = new Thickness(0, 0, 8, 0) };
        empty.Click += async (_, _) => await panel.EmptyAsync();
        panel.CountChanged += count => empty.IsEnabled = count > 0;
        SidePanelHost.Show("Trash", panel, 480, empty);
        _ = panel.LoadAsync();
    }

    // ───────────────────────── Rename ─────────────────────────

    private async Task RenameAsync(FileCard card)
    {
        DialogButton[] extra = card.File.HasDisplayName ? [new DialogButton("Reset to original", "reset")] : [];
        var result = await _dialogs.PromptAsync("Rename",
            $"Shown in the library and used as the file name for downloads. The file on the server keeps its name:\n{card.File.OriginalName}",
            card.Title, "Save", extra,
            t => t.Length > MaxNameLength ? $"That name is too long (max {MaxNameLength} characters)." : null);
        if (result is null) return;

        var newName = result.Button == "reset" ? null : result.Text;
        if (newName is not null && newName == card.Title && card.File.HasDisplayName) return; // unchanged
        try
        {
            await _store.RenameAsync(card, newName);
            _toasts.Show(newName is null ? "Name reset to the original" : $"Renamed to \"{card.DisplayTitle}\"", Glyphs.Rename);
            RefreshDetailsIfShowing(card);
            if (ReferenceEquals(card, _heroCard)) ShowHero(card);
        }
        catch (Exception ex)
        {
            ShowFailure("rename", ex);
        }
    }

    // ───────────────────────── Details / Downloads panels ─────────────────────────

    private void ShowDetails(FileCard card)
    {
        var panel = new DetailsPanel(card, _store.Api, _toasts);
        panel.PlayRequested += Open;
        panel.DownloadRequested += c => _ = DownloadAsync([c]);
        panel.RenameRequested += c => _ = RenameAsync(c);
        panel.NewLinkRequested += c => _ = CopyShareLinkAsync(c, Days7, downloadLink: false);
        SidePanelHost.Show("Details", panel, 460);
    }

    private void RefreshDetailsIfShowing(FileCard card)
    {
        if (SidePanelHost.CurrentContent is DetailsPanel details && details.Card == card) details.Refresh();
    }

    private void CloseDetailsIfShowingAny(IEnumerable<FileCard> cards)
    {
        if (SidePanelHost.CurrentContent is DetailsPanel details && cards.Contains(details.Card)) SidePanelHost.Close();
    }

    private void OnDownloadsClick(object sender, RoutedEventArgs e)
    {
        if (SidePanelHost.CurrentContent is DownloadsPanel) SidePanelHost.Close();
        else ShowDownloads();
    }

    private void ShowDownloads()
    {
        var clear = new Button { Content = "Clear finished", Style = (Style)FindResource("PanelButton"), Margin = new Thickness(0, 0, 8, 0) };
        clear.Click += (_, _) => _downloads.ClearFinished();
        SidePanelHost.Show("Downloads", new DownloadsPanel(_downloads), 440, clear);
    }

    // ───────────────────────── Multi-select ─────────────────────────

    private List<FileCard> SelectedCards() => _store.Cards.Where(c => c.IsSelected).ToList();

    private void OnCardMouseEnter(object sender, MouseEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileCard card) _hoverCard = card;
    }

    private void OnCardMouseLeave(object sender, MouseEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileCard card && ReferenceEquals(card, _hoverCard)) _hoverCard = null;
    }

    private void OnCardCheckClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FileCard card) return;
        e.Handled = true;
        Focus();
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) SelectRange(card);
        else ToggleSelected(card);
    }

    private void ToggleSelected(FileCard card)
    {
        card.IsSelected = !card.IsSelected;
        _selectionAnchor = card;
        UpdateSelectionBar();
    }

    /// <summary>Shift+click: selects everything between the last clicked card and this one (library order).</summary>
    private void SelectRange(FileCard card)
    {
        var order = VisibleCards();
        var from = _selectionAnchor is null ? -1 : order.IndexOf(_selectionAnchor);
        var to = order.IndexOf(card);
        if (from < 0 || to < 0)
        {
            ToggleSelected(card);
            return;
        }
        for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++) order[i].IsSelected = true;
        UpdateSelectionBar();
    }

    private void SelectAll()
    {
        foreach (var card in VisibleCards()) card.IsSelected = true;
        UpdateSelectionBar();
    }

    private void ClearSelection()
    {
        foreach (var card in _store.Cards) card.IsSelected = false;
        _selectionAnchor = null;
        UpdateSelectionBar();
    }

    private void UpdateSelectionBar()
    {
        var count = _store.Cards.Count(c => c.IsSelected);
        IsSelecting = count > 0;
        SelectionBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = count == 1 ? "1 selected" : $"{count} selected";
    }

    private void OnSelectionDownload(object sender, RoutedEventArgs e) => _ = DownloadAsync(SelectedCards());
    private void OnSelectionGroup(object sender, RoutedEventArgs e) => _ = GroupAsSeriesAsync(SelectedCards());
    private void OnSelectionDelete(object sender, RoutedEventArgs e) => _ = DeleteAsync(SelectedCards(), permanent: false);
    private void OnSelectAll(object sender, RoutedEventArgs e) => SelectAll();
    private void OnSelectionClear(object sender, RoutedEventArgs e) => ClearSelection();

    // ───────────────────────── Keyboard ─────────────────────────

    /// <summary>
    /// Enter play · Delete trash (Shift+Delete: permanently) · Ctrl+C copy a
    /// 7-day share link · Ctrl+A select all · Esc clear selection. They act
    /// on the selection, or else on the card under the mouse.
    /// </summary>
    private bool HandleShortcut(KeyEventArgs e)
    {
        if (SearchBox.IsKeyboardFocusWithin || SidePanelHost.IsKeyboardFocusWithin
            || ResumeOverlay.Visibility == Visibility.Visible)
            return false;

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var targets = SelectedCards();
        if (targets.Count == 0 && _hoverCard is not null) targets = [_hoverCard];

        switch (e.Key)
        {
            case Key.Escape when IsSelecting:
                ClearSelection();
                return true;
            case Key.A when ctrl:
                SelectAll();
                return true;
            case Key.Delete when targets.Count > 0:
                _ = DeleteAsync(targets, permanent: shift);
                return true;
            case Key.Enter when targets.Count == 1:
                Open(targets[0]);
                return true;
            case Key.C when ctrl && targets.Count == 1:
                _ = CopyShareLinkAsync(targets[0], Days7, downloadLink: false);
                return true;
            default:
                return false;
        }
    }

    // ───────────────────────── Seek-bar previews ─────────────────────────
    // docs/seek-preview-thumbnails.md. The server makes them; StoryboardService
    // follows the progress and updates the cards.

    private void AddStoryboardItem(MenuBuilder menu, FileCard card)
    {
        switch (card.File.StoryboardStatus)
        {
            case "processing":
                menu.Item(Glyphs.Storyboard, $"Generating previews… {card.File.StoryboardProgress}%", () => { }, enabled: false);
                break;
            case "queued":
                menu.Item(Glyphs.Storyboard, "Previews queued", () => { }, enabled: false);
                break;
            case "ready":
                menu.Item(Glyphs.Storyboard, "Regenerate previews", () => _ = GenerateStoryboardAsync(card, force: true));
                break;
            case "failed":
                menu.Item(Glyphs.Storyboard, "Retry previews", () => _ = GenerateStoryboardAsync(card, force: false));
                break;
            default:
                menu.Item(Glyphs.Storyboard, "Generate previews", () => _ = GenerateStoryboardAsync(card, force: false));
                break;
        }
    }

    // Library thumbnail + media info (docs/library-thumbnails.md): the server
    // makes them automatically; this redoes them, e.g. after a failure.
    private void AddMediaInfoItem(MenuBuilder menu, FileCard card)
    {
        if (card.File.MediaBusy)
            menu.Item(Glyphs.Refresh, "Making thumbnail…", () => { }, enabled: false);
        else
            menu.Item(Glyphs.Refresh, card.File.IsVideo ? "Refresh thumbnail" : "Read file details again",
                () => _ = RegenerateMediaInfoAsync(card));
    }

    private async Task RegenerateMediaInfoAsync(FileCard card)
    {
        try
        {
            await _store.RegenerateMediaInfoAsync(card);
            _toasts.Show(card.File.IsVideo ? $"Making a new thumbnail for \"{card.DisplayTitle}\"" : "Reading the file again", Glyphs.Refresh);
        }
        catch (Exception ex)
        {
            ShowFailure("refresh the thumbnail", ex);
        }
    }

    private async Task GenerateStoryboardAsync(FileCard card, bool force)
    {
        try
        {
            await _storyboards.GenerateAsync(card, force);
            _toasts.Show($"Making seek-bar previews for \"{card.DisplayTitle}\"", Glyphs.Storyboard);
        }
        catch (Exception ex)
        {
            ShowFailure("start making previews", ex);
        }
    }

    private async Task GenerateMissingStoryboardsAsync()
    {
        try
        {
            var queued = await _storyboards.GenerateMissingAsync();
            _toasts.Show(queued switch
            {
                0 => "Every video already has seek-bar previews",
                1 => "Making seek-bar previews for 1 video",
                _ => $"Making seek-bar previews for {queued} videos, one at a time",
            }, Glyphs.Storyboard);
        }
        catch (Exception ex)
        {
            ShowFailure("start making previews", ex);
        }
        UpdateStoryboardButton();
    }

    private async void OnGenerateMissingClick(object sender, RoutedEventArgs e) => await GenerateMissingStoryboardsAsync();

    // The header button only shows while some video has no previews.
    private void UpdateStoryboardButton()
    {
        var missing = _storyboards.MissingCount;
        GenerateMissingButton.Visibility = missing > 0 ? Visibility.Visible : Visibility.Collapsed;
        GenerateMissingButton.ToolTip = missing == 1
            ? "Generate seek-bar previews for 1 video"
            : $"Generate seek-bar previews for {missing} videos";
        GenerateMissingBadgeText.Text = missing > 99 ? "99+" : missing.ToString();
    }

    private void ShowFailure(string what, Exception ex)
    {
        App.LogToFile($"LibraryView: {what}", ex);
        var message = ex is ApiException { StatusCode: System.Net.HttpStatusCode.NotFound }
            ? $"Couldn't {what}: the server doesn't support this yet (update link-cloud and run npm run db:migrate), or the file is gone."
            : $"Couldn't {what}: {ex.Message}";
        _toasts.Show(message, Glyphs.Info, duration: TimeSpan.FromSeconds(8));
    }
}
