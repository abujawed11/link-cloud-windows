using System.Diagnostics;
using System.IO;

namespace LinkCloudPlayer.Services;

/// <summary>
/// Makes hardware decoding safe to leave on by default.
///
/// A crash inside the graphics driver during hardware decoding is native and
/// kills the process instantly - no .NET try/catch or unhandled-exception
/// handler ever runs, so the app can't react at the moment it happens. It
/// can only notice afterwards. So: while a video is playing with hardware
/// decoding, a marker file exists; it's removed when that playback ends
/// normally. If the app starts and finds a marker from a process that is no
/// longer running, the last hardware-decoded playback never ended -
/// hardware decoding is switched off, so the same crash can't repeat on
/// every launch, and the user is told.
///
/// Killing the app from Task Manager (or a power cut) mid-playback looks the
/// same, so the message only says the app closed unexpectedly, and the
/// setting can simply be turned back on.
/// </summary>
public static class HardwareDecodingGuard
{
    private static readonly string MarkerPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinkCloudPlayer",
        "hw-decoding-in-use.marker");

    private static readonly object Gate = new();
    private static bool _active;

    /// <summary>A hardware-decoded playback is starting.</summary>
    public static void Begin()
    {
        lock (Gate)
        {
            if (_active) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
                // The process id, so a second running instance isn't mistaken for a crash.
                File.WriteAllText(MarkerPath, $"{Environment.ProcessId}|{DateTime.UtcNow:O}");
                _active = true;
            }
            catch (Exception ex)
            {
                App.LogToFile("HardwareDecodingGuard.Begin", ex);
            }
        }
    }

    /// <summary>The hardware-decoded playback ended normally (or switched to software decoding).</summary>
    public static void End()
    {
        lock (Gate)
        {
            if (!_active) return;
            _active = false;
            try { File.Delete(MarkerPath); }
            catch (Exception ex) { App.LogToFile("HardwareDecodingGuard.End", ex); }
        }
    }

    /// <summary>
    /// Run once at startup. Returns true if the previous run died during
    /// hardware-decoded playback; hardware decoding has then been turned off.
    /// </summary>
    public static bool CheckPreviousRun()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return false;
            var owner = File.ReadAllText(MarkerPath).Split('|')[0];
            if (int.TryParse(owner, out var pid) && pid != Environment.ProcessId && IsOurProcessRunning(pid))
                return false; // another instance is playing right now - not a crash

            File.Delete(MarkerPath);
            var settings = AppSettings.Current;
            if (!settings.HardwareDecoding) return false;
            settings.HardwareDecoding = false;
            settings.Save();
            AppLog.Write("crash.log", "Previous run ended during hardware-decoded playback (driver crash, or the app was killed); hardware decoding turned off.");
            return true;
        }
        catch (Exception ex)
        {
            App.LogToFile("HardwareDecodingGuard.CheckPreviousRun", ex);
            return false;
        }
    }

    private static bool IsOurProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited
                   && process.ProcessName.Equals(Process.GetCurrentProcess().ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; } // no such process
    }
}
