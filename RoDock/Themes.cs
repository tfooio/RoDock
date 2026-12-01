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
        // iOS system colours: grouped background, secondary grouped background, sidebar, tint, label. Dark and Light are the two system looks; the rest only change the tint.
        new("Dark", "#000000", "#1C1C1E", "#121214", "#0A84FF", "#FFFFFF"),
        new("Light", "#F2F2F7", "#FFFFFF", "#E8E8ED", "#007AFF", "#000000"),
        new("Midnight", "#05060F", "#14172B", "#0B0D1E", "#7D7AFF", "#F2F3FF"),
        new("Forest", "#000000", "#1C1C1E", "#121214", "#30D158", "#FFFFFF"),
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
        Set("Scrim", Alpha(ink, 0.82));
        Set("Raised", Mix(card, text, 0.07));
        Set("Neutral", Mix(card, text, 0.22));
        Set("CardHi", Mix(card, text, 0.12));
        Set("BarDim", Mix(card, accent, 0.7));
        Set("Idle", Mix(text, bg, 0.50)); // system grey
        Set("TextSoft", Alpha(text, 0.16)); Set("TextEdge", Alpha(text, 0.35)); Set("TextFaint", Alpha(text, 0.10)); Set("Line", Alpha(text, 0.14));
        Set("AccentSoft", Alpha(accent, 0.18)); Set("AccentFill", Alpha(accent, 0.20));
        Set("DeepDim", Alpha(deep, 0.65)); Set("DeepOverlay", Alpha(deep, 0.95));
    }
}
