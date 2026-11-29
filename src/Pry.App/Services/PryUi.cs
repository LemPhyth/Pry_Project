using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Pry.App.Services;

/// <summary>Shared presentation primitives for programmatically built companion and studio panels.</summary>
internal static class PryUi
{
    public static TextBlock Heading(string text) => new()
    {
        Text = text,
        FontSize = 17,
        FontWeight = FontWeight.SemiBold,
        Foreground = PryVisualTheme.Get("Text"),
        TextWrapping = TextWrapping.Wrap
    };

    public static TextBlock SubHeading(string text) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeight.SemiBold,
        Foreground = PryVisualTheme.Get("Text"),
        TextWrapping = TextWrapping.Wrap
    };

    public static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        LineHeight = 19,
        Foreground = PryVisualTheme.Get("Muted"),
        TextWrapping = TextWrapping.Wrap
    };

    public static StackPanel Field(string text, Control input) => new()
    {
        Spacing = 6,
        Children =
        {
            new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = FontWeight.Medium,
                Foreground = PryVisualTheme.Get("Muted"),
                TextWrapping = TextWrapping.Wrap
            },
            input
        }
    };

    public static Border Section(Control content) => new()
    {
        Padding = new Thickness(20),
        CornerRadius = new CornerRadius(14),
        Background = PryVisualTheme.Get("Card"),
        BorderBrush = PryVisualTheme.Get("Border"),
        BorderThickness = new Thickness(1),
        Child = content
    };

    public static Border InsetCard(Control content) => new()
    {
        Padding = new Thickness(14),
        CornerRadius = new CornerRadius(12),
        Background = PryVisualTheme.Get("Sidebar"),
        BorderBrush = PryVisualTheme.Get("Border"),
        BorderThickness = new Thickness(1),
        Child = content
    };

    public static Border Footer(Control content) => new()
    {
        Padding = new Thickness(24, 12),
        Background = PryVisualTheme.Get("Panel"),
        BorderBrush = PryVisualTheme.Get("Border"),
        BorderThickness = new Thickness(0, 1, 0, 0),
        Child = content
    };

    public static Border PillBadge(string text, bool highlight = false, bool warning = false) => new()
    {
        Background = warning
            ? PryVisualTheme.Get("Button")
            : PryVisualTheme.Get(highlight ? "BadgeSurface" : "Button"),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(9, 3),
        Margin = new Thickness(0, 0, 6, 0),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = highlight || warning ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = warning
                ? PryVisualTheme.Get("Warning")
                : PryVisualTheme.Get(highlight ? "BadgeText" : "Muted")
        }
    };

    public static Border Divider() => new()
    {
        Height = 1,
        Background = PryVisualTheme.Get("Border"),
        Margin = new Thickness(0, 4)
    };

    public static WrapPanel Actions(params Control[] controls)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 8);
            panel.Children.Add(control);
        }
        return panel;
    }

    public static Border AvatarCircle(string? name, double size, out Image image, out TextBlock fallback, IBrush? background = null)
    {
        var initial = string.IsNullOrWhiteSpace(name) ? "P" : name.Trim()[0].ToString();
        fallback = new TextBlock
        {
            Text = initial,
            FontSize = Math.Max(12, size * 0.4),
            FontWeight = FontWeight.SemiBold,
            Foreground = PryVisualTheme.Get("Text"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        image = new Image
        {
            IsVisible = false,
            Stretch = Stretch.UniformToFill
        };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = background ?? PryVisualTheme.Get("Selection"),
            ClipToBounds = true,
            Child = new Grid { Children = { fallback, image } }
        };
    }
}
