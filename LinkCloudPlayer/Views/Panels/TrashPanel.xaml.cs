using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LinkCloudPlayer.Models;
using LinkCloudPlayer.Services;
using LinkCloudPlayer.Views.Controls;

namespace LinkCloudPlayer.Views.Panels;

public sealed class TrashRow(FileItem file, ImageSource? thumbnail)
{
    public FileItem File { get; } = file;
    public ImageSource? Thumbnail { get; } = thumbnail;
    public string Title => File.HasDisplayName ? File.DisplayName! : File.OriginalName;

    public string Meta
    {
        get
        {
            var left = "";
            if (File.PurgeAt is DateTime purge)
            {
                var days = (int)Math.Ceiling((purge.ToUniversalTime() - DateTime.UtcNow).TotalDays);
                left = days <= 0 ? "Deleted soon" : days == 1 ? "1 day left" : $"{days} days left";
            }
            return string.Join("  ·  ", new[] { File.SizeLabel, left }.Where(s => s.Length > 0));
        }
    }
}

/// <summary>Trash (side panel): restore, delete permanently, empty Trash, days left until purge.</summary>
public partial class TrashPanel : UserControl
{
    private readonly LibraryStore _store;
    private readonly Func<FileItem, ImageSource?> _thumbnail;
    private readonly DialogHost _dialogs;
    private readonly ToastHost _toasts;
    private List<TrashRow> _rows = [];

    /// <summary>Number of files in the Trash changed (for the header button).</summary>
    public event Action<int>? CountChanged;

    public TrashPanel(LibraryStore store, Func<FileItem, ImageSource?> thumbnail, DialogHost dialogs, ToastHost toasts)
    {
        InitializeComponent();
        _store = store;
        _thumbnail = thumbnail;
        _dialogs = dialogs;
        _toasts = toasts;
        InfoText.Text = "Loading…";
    }

    public int Count => _rows.Count;
    public long TotalBytes => _rows.Sum(r => r.File.SizeBytes);

    public async Task LoadAsync()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var files = await _store.Api.GetTrashAsync();
            _rows = files.Select(f => new TrashRow(f, _thumbnail(f))).ToList();
            List.ItemsSource = _rows;
            InfoText.Text = _rows.Count == 0
                ? "The Trash is empty."
                : $"{_rows.Count} file{(_rows.Count == 1 ? "" : "s")} · {DownloadItem.FormatBytes(TotalBytes)}. "
                  + "Files are permanently deleted 30 days after they were moved here, and count against your storage until then.";
            CountChanged?.Invoke(_rows.Count);
        }
        catch (Exception ex)
        {
            InfoText.Text = "";
            ShowError($"Couldn't load the Trash: {ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static TrashRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as TrashRow;

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        try
        {
            await _store.RestoreAsync([row.File.Id]);
            _toasts.Show($"Restored \"{row.Title}\"", Glyphs.Restore);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't restore: {ex.Message}");
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        var ok = await _dialogs.ConfirmAsync($"Delete \"{row.Title}\" permanently?",
            $"{row.File.SizeLabel}. This can't be undone.", "Delete permanently", danger: true, image: row.Thumbnail);
        if (!ok) return;
        try
        {
            await _store.Api.DeleteFileAsync(row.File.Id, permanent: true);
            _toasts.Show($"Deleted \"{row.Title}\"", Glyphs.Delete);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't delete: {ex.Message}");
        }
    }

    public async Task EmptyAsync()
    {
        if (_rows.Count == 0) return;
        var ok = await _dialogs.ConfirmAsync("Empty the Trash?",
            $"{_rows.Count} file{(_rows.Count == 1 ? "" : "s")} ({DownloadItem.FormatBytes(TotalBytes)}) will be deleted permanently. This can't be undone.",
            "Empty Trash", danger: true);
        if (!ok) return;
        try
        {
            await _store.Api.EmptyTrashAsync();
            _toasts.Show("Trash emptied", Glyphs.Delete);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't empty the Trash: {ex.Message}");
        }
    }
}
