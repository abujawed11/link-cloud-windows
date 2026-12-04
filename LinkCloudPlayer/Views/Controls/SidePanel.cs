using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LinkCloudPlayer.Views.Controls;

/// <summary>
/// Panel that slides in from the right (Details, Downloads, Trash). One at a
/// time: showing another replaces the current one. Esc, the close button or
/// a click on the dimmed area closes it.
/// </summary>
public sealed class SidePanel : Grid
{
    private readonly Border _sheet;
    private readonly TextBlock _title;
    private readonly ContentControl _body;
    private readonly StackPanel _headerActions;
    private readonly TranslateTransform _slide = new();
    private bool _closing;

    public SidePanel()
    {
        Visibility = Visibility.Collapsed;
        Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0));
        MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, this)) Close();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && IsOpen)
            {
                Close();
                e.Handled = true;
            }
        };

        _title = new TextBlock { FontSize = 20, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var close = new Button { Content = Glyphs.Close, Style = (Style)Application.Current.FindResource("IconButton"), FontSize = 13, ToolTip = "Close (Esc)" };
        close.Click += (_, _) => Close();

        var header = new DockPanel { Margin = new Thickness(24, 18, 14, 14), LastChildFill = true };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(_headerActions, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(_headerActions);
        header.Children.Add(_title);

        _body = new ContentControl { Focusable = false };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _body,
            Focusable = false,
        };

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);
        layout.Children.Add(scroll);

        _sheet = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = layout,
            RenderTransform = _slide,
            Focusable = true,
            FocusVisualStyle = null,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.6 },
        };
        TextElement.SetForeground(_sheet, Brushes.White);
        TextElement.SetFontFamily(_sheet, new FontFamily("Segoe UI"));
        Children.Add(_sheet);
    }

    public bool IsOpen => Visibility == Visibility.Visible && !_closing;

    /// <summary>What is showing (to refresh or toggle it).</summary>
    public object? CurrentContent => IsOpen ? _body.Content : null;

    public event Action? Closed;

    /// <param name="headerActions">Optional buttons next to the close button (e.g. "Empty Trash").</param>
    public void Show(string title, UIElement content, double width = 440, params UIElement[] headerActions)
    {
        var wasOpen = IsOpen;
        if (_closing)
        {
            // Re-opened while sliding out: stop that and show in place.
            _closing = false;
            _slide.BeginAnimation(TranslateTransform.XProperty, null);
            _slide.X = 0;
            wasOpen = true;
        }
        _title.Text = title;
        _body.Content = content;
        _headerActions.Children.Clear();
        foreach (var action in headerActions) _headerActions.Children.Add(action);
        _sheet.Width = width;
        Visibility = Visibility.Visible;
        if (!wasOpen)
        {
            _slide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(width, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        Dispatcher.BeginInvoke(() => _sheet.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    public void SetTitle(string title) => _title.Text = title;

    public void Close()
    {
        if (!IsOpen) return;
        _closing = true;
        var anim = new DoubleAnimation(_sheet.ActualWidth, TimeSpan.FromMilliseconds(150));
        anim.Completed += (_, _) =>
        {
            if (!_closing) return; // re-opened meanwhile
            _closing = false;
            Visibility = Visibility.Collapsed;
            _body.Content = null;
            _slide.BeginAnimation(TranslateTransform.XProperty, null);
            _slide.X = 0;
        };
        _slide.BeginAnimation(TranslateTransform.XProperty, anim);
        Closed?.Invoke();
    }
}
