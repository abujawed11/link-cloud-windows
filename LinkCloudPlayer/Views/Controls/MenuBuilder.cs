using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LinkCloudPlayer.Views.Controls;

/// <summary>
/// Builds the dark context menus (styles in Themes/Controls.xaml) in code, so
/// items can be added or left out per card, and right-click and the "⋯"
/// button share exactly the same menu.
/// </summary>
public sealed class MenuBuilder
{
    private readonly ContextMenu _menu = new();
    private ItemsControl _target;

    public MenuBuilder() => _target = _menu;

    /// <param name="glyph">Segoe Fluent Icons glyph, e.g. "".</param>
    public MenuBuilder Item(string glyph, string text, Action onClick, string? shortcut = null,
        bool danger = false, bool enabled = true, bool isChecked = false)
    {
        var item = new MenuItem
        {
            Header = text,
            Icon = glyph,
            InputGestureText = shortcut ?? "",
            IsEnabled = enabled,
            IsChecked = isChecked,
        };
        if (danger) item.Style = (Style)Application.Current.FindResource("DangerMenuItem");
        item.Click += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        _target.Items.Add(item);
        return this;
    }

    /// <summary>Adds a separator, unless it would be first or follow another separator.</summary>
    public MenuBuilder Separator()
    {
        if (_target.Items.Count > 0 && _target.Items[^1] is not System.Windows.Controls.Separator)
            _target.Items.Add(new System.Windows.Controls.Separator());
        return this;
    }

    /// <summary>
    /// A check item that flips without closing the menu (e.g. "Allow download").
    /// </summary>
    public MenuBuilder Toggle(string text, bool isChecked, Action<bool> onChanged)
    {
        var item = new MenuItem
        {
            Header = text,
            IsCheckable = true,
            IsChecked = isChecked,
            StaysOpenOnClick = true,
        };
        item.Click += (_, e) =>
        {
            e.Handled = true;
            onChanged(item.IsChecked);
        };
        _target.Items.Add(item);
        return this;
    }

    /// <summary>
    /// A submenu; items added inside <paramref name="build"/> go into it.
    /// With <paramref name="onHeaderClick"/>, clicking the item itself (not
    /// an entry of its submenu) runs that and closes the menu - e.g. "Copy
    /// share link" copies a 7-day link, while the submenu offers other expiries.
    /// </summary>
    public MenuBuilder Submenu(string glyph, string text, Action<MenuBuilder> build, Action? onHeaderClick = null,
        bool enabled = true)
    {
        var sub = new MenuItem { Header = text, Icon = glyph, IsEnabled = enabled };
        if (onHeaderClick is not null)
        {
            sub.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (!ReferenceEquals(e.Source, sub)) return; // a click inside the submenu
                e.Handled = true;
                _menu.IsOpen = false;
                onHeaderClick();
            };
        }
        var outer = _target;
        _target = sub;
        build(this);
        _target = outer;
        _target.Items.Add(sub);
        return this;
    }

    public ContextMenu Build()
    {
        // No trailing separator.
        while (_menu.Items.Count > 0 && _menu.Items[^1] is System.Windows.Controls.Separator)
            _menu.Items.RemoveAt(_menu.Items.Count - 1);
        return _menu;
    }

    /// <summary>Opens the menu at the mouse pointer.</summary>
    public static void OpenAtPointer(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>Opens the menu below <paramref name="anchor"/>, right edges aligned.</summary>
    public static void OpenBelow(ContextMenu menu, FrameworkElement anchor)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
        [
            // Below, right-aligned; flipped above if there's no room.
            new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width + 10, targetSize.Height + 4), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(targetSize.Width - popupSize.Width + 10, -popupSize.Height - 4), PopupPrimaryAxis.Horizontal),
        ];
        menu.IsOpen = true;
    }
}
