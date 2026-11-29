using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Pry.Core.Models;

namespace Pry.App.Services;

/// <summary>Shared desktop palette. Mutable brushes update XAML DynamicResources and programmatically built pages live.</summary>
public static class PryVisualTheme
{
    private static readonly Dictionary<string, SolidColorBrush> Brushes = new();

    public static SolidColorBrush Get(string name)
    {
        if (!Brushes.TryGetValue(name, out var brush))
            Brushes[name] = brush = new SolidColorBrush(Color.Parse("#F2F4F8"));
        return brush;
    }

    public static bool IsLight(ThemePreferences theme) => theme.ThemeMode.Equals("light", StringComparison.OrdinalIgnoreCase)
        || (theme.ThemeMode.Equals("system", StringComparison.OrdinalIgnoreCase)
            && Application.Current?.ActualThemeVariant == ThemeVariant.Light);

    public static Color ReadableText(Color background)
    {
        static double Linear(byte channel) => channel / 255d <= .04045
            ? channel / 255d / 12.92 : Math.Pow((channel / 255d + .055) / 1.055, 2.4);
        var luminance = .2126 * Linear(background.R) + .7152 * Linear(background.G) + .0722 * Linear(background.B);
        return luminance > .179 ? Colors.Black : Colors.White;
    }

    public static Color Blend(Color color, Color surface, double amount) => Color.FromRgb(
        (byte)Math.Round(color.R * amount + surface.R * (1 - amount)),
        (byte)Math.Round(color.G * amount + surface.G * (1 - amount)),
        (byte)Math.Round(color.B * amount + surface.B * (1 - amount)));

    public static double BackgroundVeilOpacity(bool light, bool showBackground) =>
        showBackground ? (light ? .9 : .84) : .96;

    public static void Apply(ThemePreferences theme)
    {
        var app = Application.Current;
        if (app is not null)
            app.RequestedThemeVariant = theme.ThemeMode.ToLowerInvariant() switch
            { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
        var light = IsLight(theme);
        void Set(string name, Color color)
        {
            Get(name).Color = color;
            if (app is not null) app.Resources["Pry" + name + "Brush"] = Get(name);
        }
        void Pair(string name, string day, string night) => Set(name, Color.Parse(light ? day : night));

        // Clean modern QQ NT / desktop IM neutral hierarchy
        Pair("Rail", "#EAEEF5", "#11141C");
        Pair("RailBorder", "#DCE2EC", "#1F2534");
        Pair("Sidebar", "#F6F8FB", "#161A24");
        Pair("Canvas", "#F2F4F8", "#1A1F2B");
        Pair("Header", "#F2FFFFFF", "#EB181D28");
        Pair("Panel", "#FFFFFF", "#1E2433");
        Pair("Card", "#FFFFFF", "#23293A");
        Pair("Popup", "#FFFFFF", "#252C3E");
        Pair("InputBg", "#ECEFF5", "#202636");
        Pair("Text", "#1C212D", "#F1F5FA");
        Pair("Muted", "#647084", "#98A4B8");
        Pair("Border", "#E2E7F0", "#2C3448");
        Pair("ControlBorder", "#CFD6E4", "#3B455E");
        Pair("Button", "#EDF0F6", "#272F42");
        Pair("ButtonHover", "#E2E7F1", "#323C54");
        Pair("ButtonPressed", "#D5DCE9", "#3D4966");
        Pair("HoverRow", "#E9EEF7", "#212738");
        Pair("Error", "#D63447", "#FF8FA3");
        Pair("Warning", "#A36B00", "#F4C96B");
        Pair("Online", "#22C55E", "#34D399");
        Pair("UnreadBadge", "#F04848", "#F25555");
        Pair("DangerHover", "#E81123", "#E81123");
        Pair("OverlayBackdrop", "#520B101B", "#7807090F");

        // Chat bubbles & translucent surfaces
        Pair("AssistantBubble", "#FFFFFF", "#252C3D");
        Pair("AssistantBorder", "#E5E9F2", "#333C52");
        Pair("FloatingSurface", "#F2FFFFFF", "#EB1F2534");
        Pair("FloatingBorder", "#DDE3EE", "#343E56");
        Pair("ComposerSurface", "#F7FFFFFF", "#F0181D29");

        var accent = Color.TryParse(theme.AccentColor, out var custom) ? custom : Color.Parse(light ? "#2563EB" : "#3B6CE8");
        accent = Color.FromRgb(accent.R, accent.G, accent.B);
        Set("Accent", accent);
        var accentText = ReadableText(accent);
        Set("AccentText", accentText);
        var contrastDirection = accentText == Colors.Black ? Colors.White : Colors.Black;
        Set("AccentHover", Blend(accent, contrastDirection, .9));
        Set("AccentPressed", Blend(accent, contrastDirection, .8));
        Set("Selection", Blend(accent, Get("Sidebar").Color, light ? .14 : .24));
        Set("SelectedRow", Blend(accent, Get("Sidebar").Color, light ? .13 : .22));

        // QQ-style user bubble: vibrant deep accent fill with guaranteed high-contrast foreground
        var userBubble = light
            ? (ReadableText(accent) == Colors.White ? accent : Blend(accent, Color.Parse("#1E293B"), .72))
            : Blend(accent, Color.Parse("#111728"), .74);
        Set("UserBubble", userBubble);
        Set("UserBubbleText", ReadableText(userBubble));
        Set("UserBorder", Blend(userBubble, Get("Border").Color, light ? .65 : .55));

        Set("AmbientGlow", Color.FromArgb((byte)(light ? 30 : 42), accent.R, accent.G, accent.B));
        Set("BadgeSurface", Blend(accent, Get("Card").Color, light ? .12 : .24));
        Set("BadgeText", light ? Blend(accent, Color.Parse("#151A26"), .75) : Blend(accent, Colors.White, .42));
        Set("Focus", accent);
        if (app is not null) app.Resources["SystemAccentColor"] = accent;
    }
}
