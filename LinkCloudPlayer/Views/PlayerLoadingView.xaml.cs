using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LinkCloudPlayer.Views;

/// <summary>
/// Placeholder shown while a video is being opened (player engine warming
/// up, connecting to the server). Raises <see cref="CancelRequested"/> on
/// Back / Esc / Backspace.
/// </summary>
public partial class PlayerLoadingView : UserControl
{
    private readonly DispatcherTimer _slowTimer;

    public event Action? CancelRequested;

    public PlayerLoadingView(string title)
    {
        InitializeComponent();
        TitleText.Text = title;

        // If it's taking a while, say why rather than leaving the user guessing.
        _slowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _slowTimer.Tick += (_, _) =>
        {
            _slowTimer.Stop();
            StatusText.Text = "Still loading... connecting to the server";
        };

        Loaded += (_, _) =>
        {
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
            _slowTimer.Start();
            Focus();
        };
        Unloaded += (_, _) =>
        {
            _slowTimer.Stop();
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        };
    }

    public void ShowError(string message)
    {
        _slowTimer.Stop();
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        Spinner.Visibility = Visibility.Collapsed;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xf8, 0x71, 0x71));
        StatusText.FontSize = 16;
        StatusText.Text = message;
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.Back)
        {
            e.Handled = true;
            CancelRequested?.Invoke();
        }
        base.OnPreviewKeyDown(e);
    }
}
