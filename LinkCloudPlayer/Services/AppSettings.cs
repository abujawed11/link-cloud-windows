using System.IO;
using System.Text.Json;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Small per-PC preferences (not library data - that lives on the server):
/// %LocalAppData%\LinkCloudPlayer\settings.json.
/// </summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "settings.json");

    /// <summary>Folder the last "Download to PC" was saved into.</summary>
    public string? LastDownloadFolder { get; set; }

    /// <summary>"Allow download" switch in the Copy share link menu (decision 2: on by default).</summary>
    public bool ShareAllowDownload { get; set; } = true;

    /// <summary>Player volume (0-100), restored for every video opened.</summary>
    public int PlayerVolume { get; set; } = 100;

    /// <summary>Player mute state, restored for every video opened.</summary>
    public bool PlayerMuted { get; set; }

    /// <summary>Home's Continue Watching section folded away by clicking its header.</summary>
    public bool ContinueWatchingCollapsed { get; set; }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    public static string DefaultDownloadFolder
    {
        get
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var downloads = Path.Combine(profile, "Downloads");
            return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        }
    }

    public string DownloadFolder =>
        !string.IsNullOrEmpty(LastDownloadFolder) && Directory.Exists(LastDownloadFolder)
            ? LastDownloadFolder
            : DefaultDownloadFolder;

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex)
        {
            App.LogToFile("AppSettings.Load", ex);
        }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, WriteOptions));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            App.LogToFile("AppSettings.Save", ex);
        }
    }
}
