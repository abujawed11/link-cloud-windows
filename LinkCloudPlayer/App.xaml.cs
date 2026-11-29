using System.IO;
using System.Windows;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LinkCloudPlayer.Services;

namespace LinkCloudPlayer;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Clean up logs from older builds (huge, and containing the login token) off the UI thread.
        Task.Run(AppLog.ScrubExistingLogs);

        // Managed exceptions that would otherwise close the app silently.
        // A NATIVE crash (e.g. inside libvlc's video renderer) can't be
        // caught here at all - that's what the libvlc log file is for.
        DispatcherUnhandledException += (_, args) =>
        {
            LogToFile("DispatcherUnhandledException", args.Exception);
            MessageBox.Show(args.Exception.ToString(), "Unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogToFile("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogToFile("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        Core.Initialize(); // loads libvlc from the VideoLAN.LibVLC.Windows package; must run once before any LibVLC instance

        // Did the last run die during hardware-decoded playback (e.g. a
        // graphics-driver crash)? Then hardware decoding is now off; MainWindow
        // tells the user once it's on screen.
        HardwareDecodingWasDisabled = HardwareDecodingGuard.CheckPreviousRun();

        // Load VLC's plugins now, in the background, so the first Play
        // doesn't have to (see PlayerEngine).
        PlayerEngine.Warmup();
        // Stream-cache folders left behind by a crash or a killed process.
        Task.Run(StreamCacheProxy.CleanupStale);
    }

    /// <summary>Set at startup if <see cref="HardwareDecodingGuard"/> turned hardware decoding off.</summary>
    public static bool HardwareDecodingWasDisabled { get; set; }

    public static void LogToFile(string source, Exception? ex) =>
        AppLog.Write("crash.log", $"{source}: {ex}{Environment.NewLine}");
}
