using System.Windows;
using System.Windows.Media;

namespace MediaCenter.App.Theming;

/// <summary>Formensprache der Oberfläche; die Akzentfarbe (<see cref="Palettes"/>) und Hell/Dunkel sind davon unabhängig.</summary>
public enum DesignStyle
{
    /// <summary>Milchglas: durchscheinende Flächen, feine Lichtkanten.</summary>
    Glas,

    /// <summary>Clay: deckende, weiche Flächen mit gepolsterten Kanten und Schatten.</summary>
    Clay,
}

/// <summary>Alles, worin sich die Designs unterscheiden, als Ressourcen; Vorlagen und Code binden sie per DynamicResource.</summary>
internal static class DesignResources
{
    /// <summary>Clay bringt eigene, neutrale Grundfarben mit; muss vor allem laufen, was aus den Grundfarben abgeleitet wird.</summary>
    public static void WriteBaseColors(ResourceDictionary res, DesignStyle style, bool dark)
    {
        if (style != DesignStyle.Clay) return;
        Set(res, "Bg", dark ? "#0d0f12" : "#e6eaf0");
        Set(res, "BgSoft", dark ? "#161b21" : "#eef1f5");
        Set(res, "CardBg", dark ? "#232a33" : "#f4f6f9");
        Set(res, "Ink", dark ? "#e8ecef" : "#1b2430");
        Set(res, "Muted", dark ? "#9aa3ac" : "#525d6b");
        Set(res, "Faint", dark ? "#68717b" : "#7f8a99");
        Set(res, "Track", dark ? "#1a2028" : "#d5dce5");
        Set(res, "Surface", dark ? "#161b21" : "#eef1f5");
        Set(res, "Scrim", dark ? "#e60d0f12" : "#e6e6eaf0");
    }

    public static void Write(ResourceDictionary res, DesignStyle style, bool dark, Color accent)
    {
        var clay = style == DesignStyle.Clay;
        var clear = Color.FromArgb(0, 0, 0, 0);
        var onAccent = ThemeService.Luminance(accent) > 0.5 ? Hex("#07131f") : Colors.White;
        var line = Hex(dark ? "#14e2e8f0" : "#1a0f172a");
        Color Alpha(byte alpha) => Color.FromArgb(alpha, accent.R, accent.G, accent.B);
        // Abgedunkelter Akzent für die Schattenkante der gepolsterten Akzentflächen.
        var accentShade = Color.FromArgb(0x90, (byte)(accent.R * 0.4), (byte)(accent.G * 0.4), (byte)(accent.B * 0.4));

        var none = Brushes.Transparent;
        var glassRim = dark
            ? Gradient(new Point(1, 1), ("#70FFFFFF", 0), ("#1CFFFFFF", 0.4), ("#12FFFFFF", 0.65), ("#3CFFFFFF", 1))
            : Gradient(new Point(1, 1), ("#F2FFFFFF", 0), ("#240f172a", 0.45), ("#240f172a", 0.65), ("#3C0f172a", 1));
        // Glas-Kante für Knöpfe und Pillen. Alle Kanten laufen senkrecht: diagonal würde bei breiten Pillen ein Ende hell, das andere dunkel.
        var pillRim = dark
            ? Gradient(new Point(0, 1), ("#70FFFFFF", 0), ("#18FFFFFF", 0.5), ("#30FFFFFF", 1))
            : Gradient(new Point(0, 1), ("#F2FFFFFF", 0), ("#240f172a", 0.5), ("#3C0f172a", 1));
        // Gepolstert: Licht von oben, Schatten unten. Vertieft: genau umgekehrt.
        var puffRim = dark
            ? Gradient(new Point(0, 1), ("#38FFFFFF", 0), ("#00FFFFFF", 0.45), ("#00000000", 0.55), ("#70000000", 1))
            : Gradient(new Point(0, 1), ("#FFFFFFFF", 0), ("#00FFFFFF", 0.45), ("#001b2430", 0.55), ("#2c1b2430", 1));
        var puffSheen = dark
            ? Gradient(new Point(0, 1), ("#0eFFFFFF", 0), ("#00FFFFFF", 0.45), ("#00000000", 0.6), ("#1c000000", 1))
            : Gradient(new Point(0, 1), ("#80FFFFFF", 0), ("#00FFFFFF", 0.5), ("#001b2430", 0.6), ("#0c1b2430", 1));
        var insetRim = dark
            ? Gradient(new Point(0, 1), ("#80000000", 0), ("#00000000", 0.5), ("#00FFFFFF", 0.55), ("#1cFFFFFF", 1))
            : Gradient(new Point(0, 1), ("#2c1b2430", 0), ("#001b2430", 0.5), ("#00FFFFFF", 0.55), ("#FFFFFFFF", 1));
        var accentRim = Gradient(new Point(0, 1), (Color.FromArgb(0x99, 255, 255, 255), 0), (Color.FromArgb(0, 255, 255, 255), 0.45), (Color.FromArgb(0, accentShade.R, accentShade.G, accentShade.B), 0.55), (accentShade, 1));
        var accentSheen = Gradient(new Point(0, 1), ("#38FFFFFF", 0), ("#00FFFFFF", 0.5), ("#00000000", 0.6), ("#22000000", 1));

        var surface2 = Hex(dark ? "#2d3641" : "#ffffff");
        var softShadow = Hex(dark ? "#70000000" : "#3c3a4a66");

        // --- Flächen ---
        res["GlassRimBrush"] = clay ? puffRim : glassRim;
        res["PillRimBrush"] = clay ? puffRim : pillRim;
        res["GlassSheenBrush"] = clay ? puffSheen : Gradient(new Point(0, 1), (dark ? "#20FFFFFF" : "#A0FFFFFF", 0), ("#00FFFFFF", 0.55));
        res["GlassFillBrush"] = clay
            ? Solid(Hex(dark ? "#232a33" : "#f4f6f9"))
            : Gradient(new Point(0, 1), (dark ? "#22FFFFFF" : "#C8FFFFFF", 0), (dark ? "#0EFFFFFF" : "#8CFFFFFF", 1));
        Set(res, "GlassTint", clay ? (dark ? "#232a33" : "#f4f6f9") : (dark ? "#701e293b" : "#b8ffffff"));
        Set(res, "GlassEdge", dark ? (clay ? "#14ffffff" : "#26e2e8f0") : (clay ? "#1a1b2430" : "#2a0f172a"));
        // Navigation und Mini-Player: bei Glas dunkler als die Seite und so durchlässig, dass der Inhalt darunter durchscheint.
        Set(res, "BarTint", clay ? (dark ? "#232a33" : "#f4f6f9") : (dark ? "#A8040810" : "#B8D3DAE6"));
        // Menüs, Modale, Meldungen: genug Deckkraft für Text.
        Set(res, "SheetTint", clay ? (dark ? "#232a33" : "#f4f6f9") : (dark ? "#B40b1423" : "#CCf5f7fa"));
        res["PanelRimThickness"] = new Thickness(clay ? 2 : 1);
        res["GlassBlurVisibility"] = clay ? Visibility.Collapsed : Visibility.Visible;
        res["PanelShadowColor"] = clay ? softShadow : Hex(dark ? "#50000000" : "#203a4a66");

        res["SurfaceSheenBrush"] = clay ? puffSheen : none;
        res["SurfaceRimBrush"] = clay ? puffRim : none;
        res["SurfaceShadowColor"] = clay ? softShadow : clear;

        // --- Zweitknöpfe und Pillen ---
        res["ControlFillBrush"] = clay ? Solid(surface2) : none;
        res["ControlEdgeBrush"] = clay ? none : pillRim;
        res["ControlEdgeHoverBrush"] = clay ? none : Solid(Hex(dark ? "#64748b" : "#94a3b8"));
        res["ControlSheenBrush"] = clay ? puffSheen : none;
        res["ControlRimBrush"] = clay ? puffRim : none;
        res["ControlShadowColor"] = clay ? softShadow : clear;

        // --- Akzentflächen ---
        res["AccentSheenBrush"] = accentSheen;
        res["AccentRimBrush"] = clay ? accentRim : Gradient(new Point(0, 1), ("#60FFFFFF", 0), ("#00FFFFFF", 0.5));
        res["AccentShadowColor"] = clay ? softShadow : Alpha(dark ? (byte)0x48 : (byte)0x30);

        res["ChipOnFillBrush"] = clay ? Solid(accent) : Solid(Alpha(dark ? (byte)0x28 : (byte)0x1c));
        res["ChipOnInkBrush"] = Solid(clay ? onAccent : accent);
        res["ChipOnEdgeBrush"] = clay ? none : Solid(Alpha(0x73));
        res["ChipOnRimBrush"] = clay ? accentRim : none;
        res["ChipOnShadowColor"] = clay ? softShadow : clear;

        // --- Eingaben und Regler ---
        res["InputFillBrush"] = Solid(clay ? Hex(dark ? "#161b21" : "#dde3eb") : line);
        res["InputEdgeBrush"] = clay ? none : pillRim;
        res["CheckFillBrush"] = clay ? Solid(Hex(dark ? "#161b21" : "#dde3eb")) : none;
        res["FrameEdgeBrush"] = clay ? none : Solid(Hex(dark ? "#26e2e8f0" : "#2a0f172a"));
        res["InsetRimBrush"] = clay ? insetRim : none;
        res["InputRadius"] = new CornerRadius(clay ? 19 : 10);
        res["TrackHeight"] = clay ? 8.0 : 4.0;
        res["ThumbSize"] = clay ? 18.0 : 14.0;

        // --- Warnknopf: gedämpftes Rot, unabhängig vom Farbstil ---
        var danger = Hex(dark ? (clay ? "#e58b90" : "#f0a9ad") : "#a4262c");
        res["DangerInkBrush"] = Solid(danger);
        res["DangerFillBrush"] = Solid(clay ? surface2 : Color.FromArgb(0x24, danger.R, danger.G, danger.B));
        res["DangerEdgeBrush"] = clay ? none : Solid(Color.FromArgb(0x4d, danger.R, danger.G, danger.B));

        // --- Navigation und Reiter ---
        res["NavPillBrush"] = clay
            ? Solid(accent)
            : Gradient(new Point(0, 1), (dark ? "#2eFFFFFF" : "#F0FFFFFF", 0), (dark ? "#10FFFFFF" : "#B0FFFFFF", 1));
        res["NavPillRimBrush"] = clay ? accentRim : pillRim;
        res["NavPillSheenBrush"] = clay ? accentSheen : none;
        res["NavPillShadowColor"] = clay ? softShadow : clear;
        res["NavActiveInkBrush"] = Solid(clay ? onAccent : accent);
        res["TabPillBrush"] = clay ? Solid(surface2) : none;
        res["TabLineBrush"] = clay ? none : Solid(accent);
        res["TabActiveInkBrush"] = clay ? Solid(accent) : Solid(Hex(dark ? "#f4f7fb" : "#0f172a"));

        // --- Hintergrund und Titelbild ---
        res["BackdropGlowColor"] = clay ? Alpha(0) : Alpha(dark ? (byte)0x2c : (byte)0x1c);
        res["BackdropGlow2Color"] = clay ? Alpha(0) : Alpha(dark ? (byte)0x1c : (byte)0x14);
        res["ArtBaseBrush"] = Solid(Hex(clay ? "#161b21" : "#0b1423"));

        // --- Formen ---
        res["SurfaceRadius"] = new CornerRadius(clay ? 26 : 18);
        res["PosterRadius"] = new CornerRadius(clay ? 18 : 12);
        res["MenuRadius"] = new CornerRadius(clay ? 22 : 14);
        res["DialogRadius"] = new CornerRadius(clay ? 30 : 22);
        res["PosterHoverScale"] = clay ? 1.06 : 1.035;
        res["PosterHoverBounce"] = clay ? 0.7 : 0.0;
    }

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static void Set(ResourceDictionary res, string name, string hex)
    {
        var color = Hex(hex);
        res[name + "Color"] = color;
        res[name + "Brush"] = Solid(color);
    }

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush Gradient(Point end, params (string Color, double Offset)[] stops) =>
        Gradient(end, stops.Select(s => (Hex(s.Color), s.Offset)).ToArray());

    private static LinearGradientBrush Gradient(Point end, params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = end };
        foreach (var (color, offset) in stops) brush.GradientStops.Add(new GradientStop(color, offset));
        brush.Freeze();
        return brush;
    }
}
