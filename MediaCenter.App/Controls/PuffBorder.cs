using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MediaCenter.App.Controls;

/// <summary>
/// Rahmen mit den Zutaten der Designs: weicher Schatten außen, Glanz über der Füllung und ein Lichtrand innen (bei Clay
/// die „gepolsterte“ Kante, bei Eingabefeldern die Vertiefung). Alles wird gezeichnet statt als Effekt berechnet und
/// bleibt darum auch ohne Grafikkarte billig. Ohne gesetzte Werte verhält er sich wie ein <see cref="Border"/>.
/// </summary>
public class PuffBorder : Border
{
    private const int ShadowLayers = 14;
    private const int RimLayers = 3;

    public static readonly DependencyProperty SheenProperty = Register<Brush?>(nameof(Sheen), null);
    public static readonly DependencyProperty RimProperty = Register<Brush?>(nameof(Rim), null);
    public static readonly DependencyProperty RimWidthProperty = Register(nameof(RimWidth), 1.2);
    public static readonly DependencyProperty ShadowProperty = Register(nameof(Shadow), Colors.Transparent);
    public static readonly DependencyProperty ShadowDepthProperty = Register(nameof(ShadowDepth), 4.0);
    public static readonly DependencyProperty ShadowSpreadProperty = Register(nameof(ShadowSpread), 10.0);

    private static DependencyProperty Register<T>(string name, T fallback) => DependencyProperty.Register(
        name, typeof(T), typeof(PuffBorder), new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? Sheen
    {
        get => (Brush?)GetValue(SheenProperty);
        set => SetValue(SheenProperty, value);
    }

    public Brush? Rim
    {
        get => (Brush?)GetValue(RimProperty);
        set => SetValue(RimProperty, value);
    }

    public double RimWidth
    {
        get => (double)GetValue(RimWidthProperty);
        set => SetValue(RimWidthProperty, value);
    }

    public Color Shadow
    {
        get => (Color)GetValue(ShadowProperty);
        set => SetValue(ShadowProperty, value);
    }

    public double ShadowDepth
    {
        get => (double)GetValue(ShadowDepthProperty);
        set => SetValue(ShadowDepthProperty, value);
    }

    public double ShadowSpread
    {
        get => (double)GetValue(ShadowSpreadProperty);
        set => SetValue(ShadowSpreadProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var half = Math.Min(width, height) / 2;
        var radius = Math.Min(CornerRadius.TopLeft, half);

        var shadow = Shadow;
        if (shadow.A > 0)
        {
            // Mehrere durchsichtige Lagen übereinander ergeben in der Mitte die eingestellte Deckkraft und zum Rand hin einen Verlauf.
            var alpha = 1 - Math.Pow(1 - shadow.A / 255.0, 1.0 / ShadowLayers);
            var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(alpha * 255), shadow.R, shadow.G, shadow.B));
            brush.Freeze();
            for (var i = 1; i <= ShadowLayers; i++)
            {
                var grow = ShadowSpread * i / ShadowLayers - ShadowSpread / 2;
                if (width + 2 * grow <= 0 || height + 2 * grow <= 0) continue;
                var layer = new Rect(-grow, -grow + ShadowDepth, width + 2 * grow, height + 2 * grow);
                var layerRadius = Math.Max(0, radius + grow);
                dc.DrawRoundedRectangle(brush, null, layer, layerRadius, layerRadius);
            }
        }

        base.OnRender(dc);

        if (Sheen is { } sheen) dc.DrawRoundedRectangle(sheen, null, new Rect(0, 0, width, height), radius, radius);
        if (Rim is not { } rim) return;
        var pen = new Pen(rim, RimWidth);
        for (var i = 0; i < RimLayers; i++)
        {
            var inset = RimWidth * (i + 0.5);
            if (inset >= half) break;
            dc.PushOpacity(1.0 / (i + 1));
            var innerRadius = Math.Max(0, radius - inset);
            dc.DrawRoundedRectangle(null, pen, new Rect(inset, inset, width - 2 * inset, height - 2 * inset), innerRadius, innerRadius);
            dc.Pop();
        }
    }
}
