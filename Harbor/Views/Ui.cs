using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Harbor;

/// Standard WinUI controls with the system's own styles, assembled in code.
internal static class Ui
{
    private static object Resource(string key) => Application.Current.Resources[key];

    public static TextBlock Text(string text, string style = "BodyTextBlockStyle", bool secondary = false)
    {
        var block = new TextBlock { Text = text, Style = (Style)Resource(style), TextWrapping = TextWrapping.Wrap };
        if (secondary) block.Foreground = (Brush)Resource("TextFillColorSecondaryBrush");
        return block;
    }

    public static Button Button(string text, Action click, bool accent = false)
    {
        var button = new Button { Content = text };
        if (accent) button.Style = (Style)Resource("AccentButtonStyle");
        button.Click += (_, _) => click();
        return button;
    }

    public static StackPanel Stack(double spacing, params UIElement?[] children) => Fill(new StackPanel { Spacing = spacing }, children);

    public static StackPanel Row(double spacing, params UIElement?[] children) =>
        Fill(new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing }, children);

    private static StackPanel Fill(StackPanel panel, UIElement?[] children)
    {
        foreach (var child in children) if (child is not null) panel.Children.Add(child);
        return panel;
    }

    /// Children side by side; `*` columns share the free width.
    public static Grid Columns(string widths, params FrameworkElement[] children)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var width in widths.Split(','))
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = width == "*" ? new GridLength(1, GridUnitType.Star)
                    : width == "auto" ? GridLength.Auto : new GridLength(double.Parse(width))
            });
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    public static Border Card(UIElement content) => new()
    {
        Child = content, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
        Background = (Brush)Resource("CardBackgroundFillColorDefaultBrush"),
        BorderBrush = (Brush)Resource("CardStrokeColorDefaultBrush")
    };

    /// The layout Windows Settings uses: icon, title and description, action on the right.
    public static Border SettingsCard(string glyph, string title, string description, FrameworkElement action)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        var text = Stack(0, Text(title), Text(description, "CaptionTextBlockStyle", secondary: true));
        text.VerticalAlignment = action.VerticalAlignment = VerticalAlignment.Center;
        return Card(Columns("auto,*,auto", icon, text, action));
    }

    public static StackPanel Section(string title, params UIElement?[] children) =>
        Stack(4, [Text(title, "BodyStrongTextBlockStyle"), .. children]);

    /// Centered icon, title and description for empty, busy and finished states.
    public static StackPanel Status(string glyph, string title, string description, params UIElement[] actions)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 48, Foreground = (Brush)Resource("TextFillColorSecondaryBrush") };
        var panel = Stack(12, icon, Text(title, "SubtitleTextBlockStyle"));
        if (description.Length > 0) panel.Children.Add(Text(description, secondary: true));
        foreach (var action in actions) panel.Children.Add(action);
        panel.MaxWidth = 460;
        panel.HorizontalAlignment = HorizontalAlignment.Center;
        panel.VerticalAlignment = VerticalAlignment.Center;
        foreach (var child in panel.Children.OfType<FrameworkElement>()) child.HorizontalAlignment = HorizontalAlignment.Center;
        foreach (var text in panel.Children.OfType<TextBlock>()) text.TextAlignment = TextAlignment.Center;
        return panel;
    }

    public static StackPanel ComingSoon(string glyph, string description) => Status(glyph, "HAZIRLANIR", description);

    /// Without this the title bar stays white while the app is dark.
    public static void MatchTitleBar(Window window, FrameworkElement root)
    {
        const int useImmersiveDarkMode = 20;
        void Apply()
        {
            var dark = root.ActualTheme == ElementTheme.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(WindowNative.GetWindowHandle(window), useImmersiveDarkMode, ref dark, sizeof(int));
        }
        root.ActualThemeChanged += (_, _) => Apply();
        root.Loaded += (_, _) => Apply();
        Apply();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public static ScrollViewer Page(StackPanel content)
    {
        content.MaxWidth = 900;
        content.Padding = new Thickness(0, 0, 16, 24);
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        return new ScrollViewer { Content = content };
    }

    /// Page title on the left, its controls on the right, content below.
    public static Grid Shell(string title, UIElement? controls, UIElement content)
    {
        var grid = new Grid { Padding = new Thickness(24, 16, 8, 0), RowSpacing = 16 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var heading = Text(title, "TitleTextBlockStyle");
        heading.VerticalAlignment = VerticalAlignment.Center;
        var header = Columns("*,auto", heading);
        if (controls is FrameworkElement element)
        {
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(element, 1);
            header.Children.Add(element);
        }
        Grid.SetRow((FrameworkElement)content, 1);
        grid.Children.Add(header);
        grid.Children.Add(content);
        return grid;
    }
}
