using System.IO;
using System.Text.Json;

namespace LinkCloudPlayer.Services;

/// <summary>
/// User preferences, kept in a small JSON file next to the watch progress
/// (%LocalAppData%\LinkCloudPlayer\settings.json). Missing or unreadable
/// file = defaults.
/// </summary>
public sealed class AppSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "settings.json");

    private static readonly Lazy<AppSettings> Instance = new(Load);
    public static AppSettings Current => Instance.Value;

    /// <summary>
    /// Decode video on the graphics card (Direct3D 11 / D3D11VA) instead of the
    /// CPU. Much lighter on the CPU for 4K / HEVC. Turned off automatically by
    /// <see cref="HardwareDecodingGuard"/> if the app ever dies while using it.
    /// </summary>
    public bool HardwareDecoding { get; set; } = true;

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            App.LogToFile("AppSettings.Save", ex); // a lost preference isn't worth interrupting the user
        }
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* corrupt file - fall back to defaults */ }
        return new AppSettings();
    }
}
