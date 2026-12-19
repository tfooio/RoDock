using System.Windows;
using System.Windows.Media;

namespace RoDock;

/// A colour scheme: five base colours as #RRGGBB. Everything else (borders, muted text, overlays) is derived from them in Themes.Apply.
public record Theme(string Name, string Bg, string Card, string Deep, string Accent, string Text)
{
    public static readonly string[] Slots = ["Bg", "Card", "Deep", "Accent", "Text"];

    public string Get(string slot) => slot switch { "Bg" => Bg, "Card" => Card, "Deep" => Deep, "Accent" => Accent, _ => Text };

    public Theme With(string slot, string hex) => slot switch
    {
        "Bg" => this with { Bg = hex },
        "Card" => this with { Card = hex },
        "Deep" => this with { Deep = hex },
        "Accent" => this with { Accent = hex },
        _ => this with { Text = hex },
    };
}

public static class Themes
{
    public static readonly Theme[] Presets =
    [
        // iOS system colours + seasonal & lively palettes.
        new("Dark", "#000000", "#1C1C1E", "#121214", "#0A84FF", "#FFFFFF"),
        new("Light", "#F2F2F7", "#FFFFFF", "#E8E8ED", "#007AFF", "#000000"),
        new("Christmas", "#091410", "#14261E", "#0E1C16", "#E53935", "#F4FAF6"),
        new("Winter", "#07131E", "#112436", "#0B1B29", "#5AC8FA", "#ECF7FF"),
        new("Midnight", "#05060F", "#14172B", "#0B0D1E", "#7D7AFF", "#F2F3FF"),
        new("Forest", "#000000", "#1C1C1E", "#121214", "#30D158", "#FFFFFF"),
        new("Sakura", "#140B12", "#241520", "#1A0F18", "#FF7EB6", "#FFF2F8"),
        new("Cyber", "#080714", "#15122B", "#0E0C1E", "#00E5C4", "#EEF5FF"),
        new("Sunset", "#160D0F", "#26171A", "#1C1113", "#FF6B4A", "#FFF4F0"),
        new("Matcha", "#0D1510", "#19261E", "#121D16", "#8CD867", "#F3FAF0"),
        new("Rose", "#000000", "#1C1C1E", "#121214", "#FF375F", "#FFFFFF"),
        new("Amber", "#000000", "#1C1C1E", "#121214", "#FF9F0A", "#FFFFFF"),
    ];

    /// Presets (or their saved edits) followed by the user's own themes.
    public static List<Theme> Merge(IEnumerable<Theme>? saved)
    {
        var saved2 = (saved ?? []).ToList();
        return Presets.Select(p => saved2.FirstOrDefault(s => s.Name == p.Name) ?? p)
                      .Concat(saved2.Where(s => Presets.All(p => p.Name != s.Name))).ToList();
    }

    public static Color Parse(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Colors.Magenta; } // a hand-edited bad value should be obvious, not a crash
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    static Color Alpha(Color c, double a) => Color.FromArgb((byte)Math.Round(255 * a), c.R, c.G, c.B);

    public static double Luma(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

    /// Replaces the palette brushes of the running app; every DynamicResource follows.
    public static void Apply(Theme t)
    {
        Color bg = Parse(t.Bg), card = Parse(t.Card), deep = Parse(t.Deep), accent = Parse(t.Accent), text = Parse(t.Text);
        var muted = Mix(text, bg, 0.40); // iOS secondary label is the label colour at about 60%
        var light = Luma(bg) > 0.5;
        // Ink is what sits on light text-coloured buttons and on the dark overlays: dark for light text, white for dark text.
        var ink = Luma(text) > 0.5 ? Mix(deep, Colors.Black, 0.45) : Colors.White;

        var r = Application.Current.Resources;
        void Set(string key, Color c) { var b = new SolidColorBrush(c); b.Freeze(); r[key] = b; }
        Set("Bg", bg); Set("Card", card); Set("Deep", deep); Set("Accent", accent); Set("Text", text);
        Set("Muted", muted);
        Set("Ink", ink);
        Set("OnAccent", Luma(accent) > 0.75 ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Colors.White);
        // A sheet and the cells inside it: grey sheet with white cells in light, the card colour with a lifted cell in dark.
        Set("Sheet", light ? bg : card);
        Set("Cell", light ? card : Mix(card, text, 0.07));
        // iOS system green, orange and red, darker in light mode
        Set("Good", light ? Color.FromRgb(0x34, 0xC7, 0x59) : Color.FromRgb(0x30, 0xD1, 0x58));
        Set("Warn", light ? Color.FromRgb(0xFF, 0x95, 0x00) : Color.FromRgb(0xFF, 0x9F, 0x0A));
        Set("Bad", light ? Color.FromRgb(0xFF, 0x3B, 0x30) : Color.FromRgb(0xFF, 0x45, 0x3A));
        Set("Scrim", Alpha(Colors.Black, light ? 0.28 : 0.52));
        Set("Raised", Mix(card, text, 0.07));
        Set("Neutral", Mix(card, text, 0.22));
        Set("CardHi", Mix(card, text, 0.12));
        Set("BarDim", Mix(card, accent, 0.7));
        Set("Idle", Mix(text, bg, 0.50)); // system grey
        Set("TextSoft", Alpha(text, 0.16)); Set("TextEdge", Alpha(text, 0.35)); Set("TextFaint", Alpha(text, 0.10)); Set("Line", Alpha(text, 0.14));
        Set("AccentSoft", Alpha(accent, 0.18)); Set("AccentFill", Alpha(accent, 0.20));
        Set("DeepDim", Alpha(deep, 0.65)); Set("DeepOverlay", Alpha(deep, 0.95));

        // iOS Liquid Glass surfaces: translucent fills, specular rim borders, subtle top sheen, and theme-reactive ambient glows.
        // Light mode uses subtle dark hairlines and slightly tinted pills so controls never wash out on white cards.
        Set("CardGlass", Alpha(card, light ? 0.86 : 0.68));
        Set("DeepGlass", Alpha(deep, light ? 0.84 : 0.74));
        Set("SheetGlass", Alpha(light ? card : Mix(card, text, 0.04), light ? 0.92 : 0.86));
        Set("PillGlass", light ? Alpha(Mix(card, Colors.Black, 0.06), 0.92) : Alpha(Mix(card, text, 0.12), 0.58));

        var glowA = new RadialGradientBrush(Alpha(accent, light ? 0.12 : 0.22), Colors.Transparent);
        glowA.Freeze();
        r["AmbientGlowA"] = glowA;

        var glowB = new RadialGradientBrush(Alpha(Mix(accent, light ? Color.FromRgb(0xAF, 0x52, 0xDE) : Color.FromRgb(0x5E, 0x5C, 0xE6), 0.55), light ? 0.09 : 0.16), Colors.Transparent);
        glowB.Freeze();
        r["AmbientGlowB"] = glowB;

        var rim = light
            ? new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Alpha(Colors.Black, 0.10), 0.0),
                    new(Alpha(Colors.Black, 0.05), 0.5),
                    new(Alpha(Colors.Black, 0.12), 1.0),
                },
                new Point(0, 0), new Point(1, 1))
            : new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Alpha(Colors.White, 0.24), 0.0),
                    new(Alpha(Colors.White, 0.06), 0.45),
                    new(Alpha(Colors.White, 0.13), 1.0),
                },
                new Point(0, 0), new Point(1, 1));
        rim.Freeze();
        r["GlassRim"] = rim;

        var sheen = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Alpha(Colors.White, light ? 0.18 : 0.08), 0.0),
                new(Alpha(Colors.White, 0.0), 0.34),
            },
            new Point(0, 0), new Point(0, 1));
        sheen.Freeze();
        r["GlassSheen"] = sheen;
    }
}
