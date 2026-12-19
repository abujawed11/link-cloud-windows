using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LinkCloudPlayer.Views.Controls;

public enum DialogButtonKind { Secondary, Primary, Danger }

/// <param name="Text">Button label.</param>
/// <param name="Result">What <see cref="DialogHost.ShowAsync"/> returns when it is clicked.</param>
/// <param name="IsDefault">Triggered by Enter.</param>
public record DialogButton(string Text, string Result, DialogButtonKind Kind = DialogButtonKind.Secondary,
    bool IsDefault = false);

public sealed record PromptResult(string Button, string Text);

/// <param name="Label">Shown above the box.</param>
/// <param name="Row">Fields with the same row number sit side by side.</param>
public sealed record FormField(string Label, string Text = "", int Row = 0);

/// <param name="Values">The fields' text, trimmed, in the order they were given.</param>
public sealed record FormResult(string Button, IReadOnlyList<string> Values);

public sealed class DialogOptions
{
    public string Title { get; init; } = "";
    public string? Message { get; init; }
    /// <summary>Optional image across the top (e.g. the video's thumbnail).</summary>
    public ImageSource? Image { get; init; }
    /// <summary>Optional extra content under the message (a form, a list…).</summary>
    public UIElement? Content { get; init; }
    /// <summary>The first button is placed rightmost (the usual spot for the main action).</summary>
    public IReadOnlyList<DialogButton> Buttons { get; init; } = [new("OK", "ok", DialogButtonKind.Primary, true)];
    public double Width { get; init; } = 440;
}

/// <summary>
/// In-window modal for confirmations and small forms (rename, new playlist,
/// share-link expiry). Esc or a click outside cancels (result = null).
/// Only one dialog is shown at a time; opening another cancels the first.
/// </summary>
public sealed class DialogHost : Grid
{
    private TaskCompletionSource<string?>? _pending;
    private IInputElement? _focusBefore;

    public DialogHost()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0));
        Visibility = Visibility.Collapsed;
        MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, this)) Complete(null);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Complete(null);
                e.Handled = true;
            }
        };
    }

    public bool IsOpen => _pending is not null;

    public Task<string?> ShowAsync(DialogOptions options)
    {
        Complete(null); // replace any dialog already open
        var tcs = _pending = new TaskCompletionSource<string?>();
        _focusBefore = Keyboard.FocusedElement;

        Children.Clear();
        var card = BuildCard(options, out var initialFocus);
        Children.Add(card);
        Visibility = Visibility.Visible;

        card.Opacity = 0;
        card.RenderTransform = new ScaleTransform(0.96, 0.96);
        card.RenderTransformOrigin = new Point(0.5, 0.5);
        var duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, duration));
        card.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
        card.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });

        Dispatcher.BeginInvoke(() =>
        {
            if (ReferenceEquals(_pending, tcs)) initialFocus?.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
        return tcs.Task;
    }

    /// <summary>Yes/no question. True = confirmed.</summary>
    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK",
        bool danger = false, ImageSource? image = null, string cancelText = "Cancel")
    {
        var result = await ShowAsync(new DialogOptions
        {
            Title = title,
            Message = message,
            Image = image,
            Buttons =
            [
                new(confirmText, "ok", danger ? DialogButtonKind.Danger : DialogButtonKind.Primary, IsDefault: true),
                new(cancelText, "cancel"),
            ],
        });
        return result == "ok";
    }

    /// <summary>Asks for one line of text. Null = cancelled. <paramref name="validate"/> returns an error message, or null when the text is fine.</summary>
    public async Task<string?> PromptAsync(string title, string? message = null, string initialText = "",
        string confirmText = "Save", Func<string, string?>? validate = null)
    {
        var result = await PromptAsync(title, message, initialText, confirmText, [], validate);
        return result?.Button == "ok" ? result.Text : null;
    }

    /// <summary>
    /// Like <see cref="PromptAsync(string, string?, string, string, Func{string, string?}?)"/>, with extra
    /// buttons (e.g. "Reset to original"). Returns the button clicked ("ok" for the confirm button) and
    /// the text; extra buttons skip validation. Null = cancelled.
    /// </summary>
    public async Task<PromptResult?> PromptAsync(string title, string? message, string initialText,
        string confirmText, IReadOnlyList<DialogButton> extraButtons, Func<string, string?>? validate = null)
    {
        var box = MakeTextBox(initialText);
        var error = MakeErrorText();
        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(error);

        while (true)
        {
            var result = await ShowAsync(new DialogOptions
            {
                Title = title,
                Message = message,
                Content = panel,
                Buttons =
                [
                    new(confirmText, "ok", DialogButtonKind.Primary, IsDefault: true),
                    new("Cancel", "cancel"),
                    .. extraButtons,
                ],
            });
            if (result is null or "cancel") return null;

            var text = box.Text.Trim();
            if (result != "ok") return new PromptResult(result, text);
            var problem = validate?.Invoke(text) ?? (text.Length == 0 ? "Please enter a name." : null);
            if (problem is null) return new PromptResult("ok", text);
            error.Text = problem;
            error.Visibility = Visibility.Visible;
            panel.Children.Clear(); // detach so the next ShowAsync can re-parent them
            panel = new StackPanel();
            panel.Children.Add(box);
            panel.Children.Add(error);
        }
    }

    /// <summary>
    /// A small form of text fields. Returns the button clicked ("ok" for the
    /// confirm button) and the fields' text; extra buttons skip validation.
    /// <paramref name="validate"/> returns an error message, or null when the
    /// values are fine. Null = cancelled.
    /// </summary>
    public async Task<FormResult?> FormAsync(string title, string? message, IReadOnlyList<FormField> fields,
        string confirmText, Func<IReadOnlyList<string>, string?>? validate = null,
        IReadOnlyList<DialogButton>? extraButtons = null)
    {
        var boxes = fields.Select(f => MakeTextBox(f.Text)).ToList();
        var error = MakeErrorText();

        StackPanel Layout()
        {
            var panel = new StackPanel();
            foreach (var row in fields.Select((f, i) => (f, i)).GroupBy(x => x.f.Row).OrderBy(g => g.Key))
            {
                var grid = new Grid { Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 12, 0, 0) };
                var column = 0;
                foreach (var (field, i) in row)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition());
                    var cell = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 12, 0, 0, 0) };
                    cell.Children.Add(new TextBlock
                    {
                        Text = field.Label,
                        FontSize = 12.5,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xB3, 0xB3, 0xB3)),
                        Margin = new Thickness(0, 0, 0, 5),
                    });
                    (boxes[i].Parent as Panel)?.Children.Remove(boxes[i]); // re-parent on a retry
                    cell.Children.Add(boxes[i]);
                    Grid.SetColumn(cell, column++);
                    grid.Children.Add(cell);
                }
                panel.Children.Add(grid);
            }
            (error.Parent as Panel)?.Children.Remove(error);
            panel.Children.Add(error);
            return panel;
        }

        while (true)
        {
            var result = await ShowAsync(new DialogOptions
            {
                Title = title,
                Message = message,
                Content = Layout(),
                Buttons =
                [
                    new(confirmText, "ok", DialogButtonKind.Primary, IsDefault: true),
                    new("Cancel", "cancel"),
                    .. extraButtons ?? [],
                ],
            });
            if (result is null or "cancel") return null;

            var values = boxes.Select(b => b.Text.Trim()).ToList();
            if (result != "ok") return new FormResult(result, values);
            var problem = validate?.Invoke(values);
            if (problem is null) return new FormResult("ok", values);
            error.Text = problem;
            error.Visibility = Visibility.Visible;
        }
    }

    private static TextBox MakeTextBox(string text)
    {
        var box = new TextBox
        {
            Text = text,
            FontSize = 14,
            Padding = new Thickness(8, 7, 8, 7),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
            BorderThickness = new Thickness(1),
            SelectionBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x09, 0x14)),
        };
        box.Loaded += (_, _) => box.SelectAll();
        return box;
    }

    private static TextBlock MakeErrorText() => new()
    {
        Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
        FontSize = 12.5,
        Margin = new Thickness(0, 6, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

    private void Complete(string? result)
    {
        var tcs = _pending;
        if (tcs is null) return;
        _pending = null;
        Visibility = Visibility.Collapsed;
        Children.Clear();
        if (_focusBefore is UIElement el && el.IsVisible) el.Focus();
        _focusBefore = null;
        tcs.TrySetResult(result);
    }

    private Border BuildCard(DialogOptions options, out IInputElement? initialFocus)
    {
        initialFocus = null;
        var root = new StackPanel();

        if (options.Image is not null)
        {
            var image = new Border
            {
                Height = 200,
                CornerRadius = new CornerRadius(8, 8, 0, 0),
                Background = new ImageBrush(options.Image) { Stretch = Stretch.UniformToFill },
                Child = new Border
                {
                    CornerRadius = new CornerRadius(8, 8, 0, 0),
                    Background = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0),
                        EndPoint = new Point(0, 1),
                        GradientStops =
                        {
                            new GradientStop(Color.FromArgb(0, 0x18, 0x18, 0x18), 0.45),
                            new GradientStop(Color.FromRgb(0x18, 0x18, 0x18), 1),
                        },
                    },
                },
            };
            root.Children.Add(image);
        }

        var body = new StackPanel { Margin = new Thickness(26, options.Image is null ? 24 : 4, 26, 22) };
        body.Children.Add(new TextBlock
        {
            Text = options.Title,
            FontSize = 21,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrEmpty(options.Message))
        {
            body.Children.Add(new TextBlock
            {
                Text = options.Message,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB3, 0xB3, 0xB3)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
                LineHeight = 20,
            });
        }
        if (options.Content is not null)
        {
            if (options.Content is FrameworkElement fe) fe.Margin = new Thickness(0, 16, 0, 0);
            body.Children.Add(options.Content);
            initialFocus = FirstFocusable(options.Content);
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0),
            FlowDirection = FlowDirection.RightToLeft, // first button rightmost
        };
        foreach (var spec in options.Buttons)
        {
            var styleKey = spec.Kind switch
            {
                DialogButtonKind.Primary => "DialogPrimaryButton",
                DialogButtonKind.Danger => "DialogDangerButton",
                _ => "DialogButton",
            };
            var button = new Button
            {
                Content = spec.Text,
                Style = (Style)Application.Current.FindResource(styleKey),
                IsDefault = spec.IsDefault,
                Margin = new Thickness(10, 0, 0, 0),
                FlowDirection = FlowDirection.LeftToRight,
            };
            var result = spec.Result;
            button.Click += (_, _) => Complete(result);
            buttons.Children.Add(button);
            if (spec.IsDefault && initialFocus is null) initialFocus = button;
        }
        if (initialFocus is null && buttons.Children.Count > 0) initialFocus = (IInputElement)buttons.Children[0];
        body.Children.Add(buttons);
        root.Children.Add(body);

        var card = new Border
        {
            Width = options.Width,
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = root,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = 0.6 },
        };
        TextElement.SetForeground(card, Brushes.White);
        TextElement.SetFontFamily(card, new FontFamily("Segoe UI"));
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
        return card;
    }

    private static IInputElement? FirstFocusable(DependencyObject root)
    {
        if (root is Control { Focusable: true } el) return el;
        if (root is Panel p)
            foreach (UIElement child in p.Children)
                if (FirstFocusable(child) is { } found) return found;
        if (root is Decorator { Child: { } c }) return FirstFocusable(c);
        if (root is ContentControl { Content: DependencyObject d }) return FirstFocusable(d);
        return null;
    }
}
