using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views.Panels;

/// <summary>
/// One file's details (side panel): name, original file name, size, date
/// added, source URL, duration, resolution, codecs, languages, and its active
/// share links with Revoke.
/// </summary>
public partial class DetailsPanel : UserControl
{
    private readonly ApiClient _api;
    private readonly ToastHost _toasts;

    public FileCard Card { get; }

    public event Action<FileCard>? PlayRequested;
    public event Action<FileCard>? DownloadRequested;
    public event Action<FileCard>? RenameRequested;
    /// <summary>"Copy new link": the host creates and copies a link, then calls <see cref="LoadSharesAsync"/>.</summary>
    public event Action<FileCard>? NewLinkRequested;

    public DetailsPanel(FileCard card, ApiClient api, ToastHost toasts)
    {
        InitializeComponent();
        Card = card;
        _api = api;
        _toasts = toasts;
        Refresh();
        Loaded += async (_, _) => await LoadSharesAsync();
    }

    /// <summary>Re-reads the card (after a rename, or when media info arrives).</summary>
    public void Refresh()
    {
        var card = Card;
        var file = card.File;
        var info = card.Info;

        Thumb.ImageSource = card.Thumbnail;
        ThumbBox.Visibility = card.Thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Text = card.DisplayTitle;
        MetaText.Text = card.MetaLine;
        PlayButton.Visibility = card.IsPlayable ? Visibility.Visible : Visibility.Collapsed;
        PlayText.Text = card.HasProgress ? card.ResumeLabel : "Play";

        InfoGrid.Children.Clear();
        InfoGrid.RowDefinitions.Clear();
        AddRow("Name", card.DisplayTitle);
        AddRow("File name", file.OriginalName);
        AddRow("Size", $"{file.SizeLabel}  ({file.SizeBytes:N0} bytes)");
        AddRow("Added", file.CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm"));
        AddRow("Type", file.MimeType ?? "Unknown");
        if (card.DurationLabel is { } duration) AddRow("Duration", duration);
        if (info is { Width: > 0, Height: > 0 })
            AddRow("Resolution", $"{info.Width} × {info.Height}{ResolutionName(info.Height!.Value)}");
        if (info?.VideoCodecName is { } vc) AddRow("Video", vc);
        if (info?.AudioCodecNames is { Count: > 0 } ac) AddRow("Audio", string.Join(", ", ac));
        if (card.HasLanguages) AddRow("Audio languages", string.Join(", ", card.Languages));
        if (info is not null) AddRow("Subtitles", info.SubtitleLanguages is { Count: > 0 } subs ? string.Join(", ", subs) : "None");
        if (file.IsVideo) AddRow("Seek previews", card.StoryboardLabel);
        if (!string.IsNullOrWhiteSpace(file.SourceUrl)) AddRow("Source", file.SourceUrl, copyable: true);

        // The server reads these once per file (docs/library-thumbnails.md).
        string? note = !card.IsPlayable ? null : file.MediaStatus switch
        {
            "queued" or "processing" => "Reading technical details on the server…",
            "failed" => string.IsNullOrWhiteSpace(file.MediaError)
                ? "Technical details couldn't be read for this file."
                : $"Technical details couldn't be read: {file.MediaError}",
            "ready" => null,
            _ => info is null ? "Technical details haven't been read for this file yet." : null,
        };
        ProbingText.Text = note ?? "";
        ProbingText.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string ResolutionName(int height) => height switch
    {
        >= 2000 => "  (4K)",
        >= 1000 => "  (1080p)",
        >= 700 => "  (720p)",
        >= 560 => "  (576p)",
        >= 460 => "  (480p)",
        _ => "",
    };

    private void AddRow(string label, string value, bool copyable = false)
    {
        var row = InfoGrid.RowDefinitions.Count;
        InfoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var name = new TextBlock { Text = label, Foreground = new SolidColorBrush(Color.FromRgb(0x8C, 0x8C, 0x8C)), FontSize = 13, Margin = new Thickness(0, 0, 8, 8) };
        Grid.SetRow(name, row);
        InfoGrid.Children.Add(name);

        UIElement content;
        var text = new TextBox
        {
            // A read-only, borderless TextBox so the value can be selected and copied.
            Text = value,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Brushes.White,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0),
            Margin = new Thickness(-2, 0, 0, 8),
            SelectionBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x09, 0x14)),
            MaxHeight = 80,
        };
        if (copyable)
        {
            var copy = new Button
            {
                Content = Glyphs.Link,
                Style = (Style)Application.Current.FindResource("IconButton"),
                Width = 26,
                Height = 26,
                FontSize = 12,
                ToolTip = "Copy",
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6, -4, 0, 0),
            };
            copy.Click += (_, _) =>
            {
                if (ClipboardHelper.TrySetText(value)) _toasts.Show("Copied", Glyphs.Check);
            };
            var dock = new DockPanel();
            DockPanel.SetDock(copy, Dock.Right);
            dock.Children.Add(copy);
            dock.Children.Add(text);
            content = dock;
        }
        else
        {
            content = text;
        }
        Grid.SetRow(content, row);
        Grid.SetColumn(content, 1);
        InfoGrid.Children.Add(content);
    }

    public async Task LoadSharesAsync()
    {
        try
        {
            var shares = await _api.GetSharesAsync(Card.File.Id);
            SharesList.ItemsSource = shares;
            SharesText.Text = shares.Count == 0 ? "No active links. “Copy new link” makes one that works for 7 days." : "";
            SharesText.Visibility = shares.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            SharesText.Text = $"Couldn't load share links: {ex.Message}";
            SharesText.Visibility = Visibility.Visible;
        }
    }

    private async void OnRevoke(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ShareLink link) return;
        try
        {
            await _api.RevokeShareAsync(link.Id);
            _toasts.Show("Link revoked — it no longer works", Glyphs.Check);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Couldn't revoke the link: {ex.Message}", Glyphs.Info);
        }
        await LoadSharesAsync();
    }

    private void OnPlay(object sender, RoutedEventArgs e) => PlayRequested?.Invoke(Card);
    private void OnDownload(object sender, RoutedEventArgs e) => DownloadRequested?.Invoke(Card);
    private void OnRename(object sender, RoutedEventArgs e) => RenameRequested?.Invoke(Card);
    private void OnNewLink(object sender, RoutedEventArgs e) => NewLinkRequested?.Invoke(Card);
}
