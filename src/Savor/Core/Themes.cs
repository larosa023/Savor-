using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Savor.Core;

/// <summary>
/// Colour themes. A theme only swaps Savor's shared colours (the brushes every page uses through DynamicResource),
/// once, when it's picked or at start-up: nothing runs in the background and drawing costs exactly the same.
/// Status colours (recording red, buffer green, the level meter) stay the same in every theme.
/// </summary>
public static class Themes
{
    public sealed record Theme(string Id, string Name, string Bg, string Surface, string Surface2, string Surface3, string Line,
                               string Text, string Muted, string Faint, string Accent, string OnAccent);

    public static readonly Theme[] All =
    {
        new("ember",    "Ember",    "#0E0F11", "#16171A", "#1E1F23", "#2A2B30", "#26282D", "#EDEDEF", "#8C8F98", "#5B5E66", "#FF7A45", "#1A0E08"),
        new("midnight", "Midnight", "#0B0E14", "#121722", "#19202D", "#242C3B", "#1F2633", "#E8ECF4", "#8A93A6", "#586074", "#5B9BFF", "#06122A"),
        new("ocean",    "Ocean",    "#0A1012", "#10181B", "#162125", "#202D32", "#1B262A", "#E6EFF1", "#87989C", "#566468", "#2DD4BF", "#032521"),
        new("forest",   "Forest",   "#0B100D", "#111813", "#18211B", "#222D25", "#1D2620", "#E7EFE9", "#89978D", "#57645B", "#3DDC84", "#062312"),
        new("violet",   "Violet",   "#0F0D14", "#16131E", "#1E1A28", "#2A2536", "#25202F", "#ECE9F3", "#9089A0", "#5E576E", "#A78BFA", "#160C2E"),
        new("rose",     "Rose",     "#110D0F", "#191316", "#221A1E", "#2E2429", "#282024", "#F2E9EC", "#9C8A91", "#67585E", "#FF6B9A", "#2A0A15"),
        new("graphite", "Graphite", "#0D0D0D", "#151515", "#1C1C1C", "#282828", "#242424", "#EDEDED", "#8E8E8E", "#5C5C5C", "#E8E8E8", "#111111"),
        new("oled",     "OLED black", "#000000", "#080808", "#101011", "#1B1B1E", "#18181B", "#EDEDEF", "#8C8F98", "#5B5E66", "#FF7A45", "#1A0E08"),
    };

    public static Theme Get(string? id) => All.FirstOrDefault(t => t.Id == id) ?? All[0];

    static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static Color Alpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    static Color Mix(Color a, Color b, double t) =>
        Color.FromRgb((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    /// <summary>The brushes a theme sets, by resource key.</summary>
    public static Dictionary<string, Color> Colors(Theme t)
    {
        Color bg = C(t.Bg), s1 = C(t.Surface), s2 = C(t.Surface2), s3 = C(t.Surface3), text = C(t.Text), accent = C(t.Accent);
        return new()
        {
            ["Bg"] = bg, ["Surface"] = s1, ["Surface2"] = s2, ["Surface3"] = s3, ["Line"] = C(t.Line),
            ["Text"] = text, ["Muted"] = C(t.Muted), ["Faint"] = C(t.Faint),
            ["Accent"] = accent, ["AccentSoft"] = Alpha(accent, 0x26), ["AccentTint"] = Alpha(accent, 0x1F), ["AccentEdge"] = Alpha(accent, 0x55),
            ["OnAccent"] = C(t.OnAccent),
            // borders and hover fills: a step lighter than the top surface, toward the text colour
            ["Edge"] = Mix(s3, text, 0.046), ["EdgeHi"] = Mix(s3, text, 0.082), ["Hover"] = Mix(s3, text, 0.097),
            // see-through panels and chips over pictures
            ["Glass"] = Alpha(s2, 0xE6), ["GlassStrong"] = Alpha(s2, 0xF2), ["Scrim"] = Alpha(bg, 0xB3), ["ScrimStrong"] = Alpha(bg, 0xD9),
        };
    }

    /// <summary>Puts a theme's colours in place. Everything on screen follows straight away.</summary>
    public static void Apply(Theme t)
    {
        var res = Application.Current.Resources;
        foreach (var (key, c) in Colors(t))
        {
            var b = new SolidColorBrush(c);
            b.Freeze(); // frozen brushes are the cheapest to draw
            res[key + "Brush"] = b;
            res[key + "Color"] = c;
        }
    }
}
