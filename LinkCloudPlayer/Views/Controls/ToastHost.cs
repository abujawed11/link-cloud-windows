using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LinkCloudPlayer.Views.Controls;

/// <summary>
/// Bottom-right stack of notifications ("Link copied", "Moved to Trash — Undo",
/// "Downloading… 42%"). Put one over the window's content; it only takes up
/// the space its toasts need, so clicks elsewhere pass through.
/// </summary>
public sealed class ToastHost : StackPanel
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(4);
    private const int MaxToasts = 4;

    public ToastHost()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 24, 24);
    }

    /// <summary>
    /// Shows a toast. <paramref name="duration"/> = how long before it hides by
    /// itself; <see cref="Timeout.InfiniteTimeSpan"/> keeps it until closed (use
    /// that for progress toasts and close it through the returned handle).
    /// </summary>
    public Toast Show(string message, string? glyph = null, string? actionText = null,
        Action? action = null, TimeSpan? duration = null)
    {
        var toast = new Toast(this, message, glyph, actionText, action);
        while (Children.Count >= MaxToasts && Children[0] is FrameworkElement oldest)
            Children.Remove(oldest);
        Children.Add(toast.Element);
        toast.AnimateIn();
        toast.StartTimer(duration ?? DefaultDuration);
        return toast;
    }

    internal void Remove(FrameworkElement element) => Children.Remove(element);
}

/// <summary>Handle to one shown toast: update its text or progress, or close it.</summary>
public sealed class Toast
{
    private readonly ToastHost _host;
    private readonly TextBlock _text;
    private readonly ProgressBar _progress;
    private readonly DispatcherTimer _timer = new();
    private bool _closed;

    internal Border Element { get; }

    internal Toast(ToastHost host, string message, string? glyph, string? actionText, Action? action)
    {
        _host = host;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        if (glyph is not null)
        {
            var icon = new TextBlock
            {
                Text = glyph,
                Style = (Style)Application.Current.FindResource("IconGlyph"),
                Margin = new Thickness(0, 0, 12, 0),
            };
            grid.Children.Add(icon);
        }

        _text = new TextBlock
        {
            Text = message,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 300,
        };
        Grid.SetColumn(_text, 1);
        grid.Children.Add(_text);

        if (actionText is not null)
        {
            var button = new Button
            {
                Content = actionText,
                Style = (Style)Application.Current.FindResource("ToastActionButton"),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.Click += (_, _) =>
            {
                Close();
                action?.Invoke();
            };
            Grid.SetColumn(button, 2);
            grid.Children.Add(button);
        }

        var close = new Button
        {
            Content = "",
            Style = (Style)Application.Current.FindResource("IconButton"),
            Width = 26,
            Height = 26,
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB3, 0xB3, 0xB3)),
            Margin = new Thickness(6, 0, -6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Dismiss",
        };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 3);
        grid.Children.Add(close);

        _progress = new ProgressBar
        {
            Height = 3,
            Minimum = 0,
            Maximum = 1,
            Margin = new Thickness(0, 10, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0x09, 0x14)),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetRow(_progress, 1);
        Grid.SetColumnSpan(_progress, 4);
        grid.Children.Add(_progress);

        Element = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 12, 12, 12),
            Margin = new Thickness(0, 10, 0, 0),
            MinWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = grid,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = 0.5 },
            RenderTransform = new TranslateTransform(),
            Opacity = 0,
        };
        TextElement.SetForeground(Element, Brushes.White);
        TextElement.SetFontFamily(Element, new FontFamily("Segoe UI"));

        // Hovering pauses the auto-hide so there is time to hit "Undo".
        Element.MouseEnter += (_, _) => _timer.Stop();
        Element.MouseLeave += (_, _) => { if (_timer.Interval > TimeSpan.Zero && !_closed) _timer.Start(); };
        _timer.Tick += (_, _) => Close();
    }

    public bool IsClosed => _closed;

    public string Message
    {
        get => _text.Text;
        set => _text.Text = value;
    }

    /// <summary>0..1 shows a progress bar under the text; null hides it; NaN = indeterminate.</summary>
    public double? Progress
    {
        get => _progress.Visibility == Visibility.Visible ? _progress.Value : null;
        set
        {
            if (value is null)
            {
                _progress.Visibility = Visibility.Collapsed;
                return;
            }
            _progress.Visibility = Visibility.Visible;
            _progress.IsIndeterminate = double.IsNaN(value.Value);
            if (!_progress.IsIndeterminate) _progress.Value = Math.Clamp(value.Value, 0, 1);
        }
    }

    /// <summary>Restarts the auto-hide timer, e.g. when a progress toast finishes.</summary>
    public void CloseAfter(TimeSpan delay) => StartTimer(delay);

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _timer.Stop();
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150));
        fade.Completed += (_, _) => _host.Remove(Element);
        Element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    internal void StartTimer(TimeSpan duration)
    {
        _timer.Stop();
        if (duration == Timeout.InfiniteTimeSpan || duration <= TimeSpan.Zero)
        {
            _timer.Interval = TimeSpan.Zero;
            return;
        }
        _timer.Interval = duration;
        if (!Element.IsMouseOver) _timer.Start();
    }

    internal void AnimateIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        ((TranslateTransform)Element.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }
}
