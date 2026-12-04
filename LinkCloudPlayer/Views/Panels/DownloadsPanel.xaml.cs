using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LinkCloudPlayer.Services;

namespace LinkCloudPlayer.Views.Panels;

/// <summary>The download queue (side panel): progress, cancel, retry, show in folder.</summary>
public partial class DownloadsPanel : UserControl
{
    private readonly DownloadManager _downloads;

    public DownloadsPanel(DownloadManager downloads)
    {
        InitializeComponent();
        _downloads = downloads;
        List.ItemsSource = downloads.Items;
        UpdateEmpty();
        downloads.ItemChanged += OnItemChanged;
        Unloaded += (_, _) => downloads.ItemChanged -= OnItemChanged;
        Loaded += (_, _) =>
        {
            downloads.ItemChanged -= OnItemChanged;
            downloads.ItemChanged += OnItemChanged;
            UpdateEmpty();
        };
    }

    private void OnItemChanged(DownloadItem? item) => UpdateEmpty();

    private void UpdateEmpty() =>
        EmptyText.Visibility = _downloads.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private static DownloadItem? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as DownloadItem;

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) _downloads.Cancel(item);
    }

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) _downloads.Retry(item);
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) _downloads.Remove(item);
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { } item) ShowInFolder(item.TargetPath);
    }

    /// <summary>Opens Explorer with the file selected (or just its folder if it's gone).</summary>
    public static void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.LogToFile("ShowInFolder", ex);
        }
    }
}
