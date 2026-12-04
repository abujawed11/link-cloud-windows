using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LinkCloudPlayer.Views;

/// <summary>
/// Spins the loading spinners in phase with one shared clock. Opening a video
/// shows two spinners in turn (PlayerLoadingView, then the player's own
/// startup cover in PlayerControlsWindow). Starting each one from 0° made the
/// spinner visibly jump back at the handoff; phase-locked, the handoff can't be seen.
/// </summary>
internal static class SpinnerAnimation
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(0.9);
    private static readonly long Epoch = Stopwatch.GetTimestamp();

    public static void Start(RotateTransform rotate)
    {
        var phase = TimeSpan.FromTicks(Stopwatch.GetElapsedTime(Epoch).Ticks % Period.Ticks);
        rotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, Period)
            {
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = -phase, // a negative BeginTime means "started that long ago"
            });
    }

    public static void Stop(RotateTransform rotate) =>
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
}
