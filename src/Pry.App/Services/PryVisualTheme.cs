using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Pry.Core.Models;

namespace Pry.App.Services;

/// <summary>Shared desktop palette. Mutable brushes also update programmatically built pages.</summary>
public static class PryVisualTheme
{
    private static readonly Dictionary<string, SolidColorBrush> Brushes = new();

    public static SolidColorBrush Get(string name)
    {
        if (!Brushes.TryGetValue(name, out var brush))
            Brushes[name] = brush = new SolidColorBrush(Color.Parse("#F2EDF7"));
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
        Pair("Canvas", "#F6F3FA", "#13101B");
        Pair("Panel", "#EFEBF5", "#1C1726");
        Pair("Card", "#FFFFFF", "#252033");
        Pair("Popup", "#FFFFFF", "#252033");
        Pair("Text", "#262030", "#F3EFFA");
        Pair("Muted", "#6A607A", "#B7ACC9");
        Pair("Border", "#E2DAE9", "#3B314E");
        Pair("ControlBorder", "#C7BDD4", "#54476B");
        Pair("Button", "#ECE6F4", "#2E273D");
        Pair("ButtonHover", "#E2D9EC", "#3C3350");
        Pair("ButtonPressed", "#D5C9E3", "#493E61");
        Pair("Error", "#B4344B", "#FF9EB0");
        Pair("Warning", "#8A5E08", "#F0C96E");
        Pair("AssistantBubble", "#FFFFFF", "#262034");
        Pair("AssistantBorder", "#E7E0F0", "#3D3352");
        Pair("FloatingSurface", "#EBFFFFFF", "#E61E192B");
        Pair("FloatingBorder", "#DDD4E8", "#423757");
        Pair("ComposerSurface", "#F8FFFFFF", "#F0241F32");
        var accent = Color.TryParse(theme.AccentColor, out var custom) ? custom : Color.Parse(light ? "#7C4DA8" : "#C5A0E6");
        accent = Color.FromRgb(accent.R, accent.G, accent.B);
        Set("Accent", accent);
        Set("AccentText", ReadableText(accent));
        var contrastDirection = ReadableText(accent) == Colors.Black ? Colors.White : Colors.Black;
        Set("AccentHover", Blend(accent, contrastDirection, .9));
        Set("AccentPressed", Blend(accent, contrastDirection, .8));
        Set("Selection", Blend(accent, Get("Panel").Color, light ? .15 : .24));
        Set("UserBubble", Blend(accent, Get("Card").Color, light ? .16 : .28));
        Set("UserBorder", Blend(accent, Get("Border").Color, light ? .32 : .42));
        Set("AmbientGlow", Color.FromArgb((byte)(light ? 44 : 64), accent.R, accent.G, accent.B));
        Set("BadgeSurface", Blend(accent, Get("Card").Color, light ? .14 : .26));
        Set("BadgeText", light ? Blend(accent, Color.Parse("#1F162B"), .72) : Blend(accent, Colors.White, .45));
        Set("Focus", Color.Parse(light ? "#7C4DA8" : "#D4B6EE"));
        if (app is not null) app.Resources["SystemAccentColor"] = accent;
    }
}
