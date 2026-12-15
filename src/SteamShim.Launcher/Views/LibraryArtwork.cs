using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SteamShim.Launcher.Views;

/// <summary>Original, scalable landscape for the library. No network or cover files required.</summary>
public sealed class LibraryArtwork : Control
{
    public static readonly StyledProperty<int> VariantProperty = AvaloniaProperty.Register<
        LibraryArtwork,
        int
    >(nameof(Variant));

    public int Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    static LibraryArtwork() => AffectsRender<LibraryArtwork>(VariantProperty);

    private static LinearGradientBrush Gradient(bool horizontal, params (double Stop, string Hex)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(horizontal ? 1 : 0, horizontal ? 0 : 1, RelativeUnit.Relative),
        };
        foreach (var (stop, hex) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(hex), stop));
        }
        return brush;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 1 || h < 1)
        {
            return;
        }

        var (night, dusk, glow, ridge, valley, sun) = (Variant % 3) switch
        {
            1 => ("#091C34", "#336AA9", "#75E9D1", "#24647E", "#163E60", "#C5FFF0"),
            2 => ("#221838", "#875393", "#FFB28A", "#804875", "#4A305D", "#FFE6AB"),
            _ => ("#161741", "#624FB4", "#FEA2BB", "#754BA3", "#413675", "#FFD2A0"),
        };
        var random = new Random(79 + Variant);
        var bounds = new Rect(Bounds.Size);
        var xSun = w * 0.762;
        var ySun = h * 0.411;
        var radius = Math.Min(h * 0.186, w * 0.103);
        var horizon = h * 0.694;
        using var clip = context.PushClip(bounds);
        context.DrawRectangle(
            Gradient(false, (0, night), (0.44, dusk), (0.69, glow), (1, night)),
            null,
            bounds
        );
        var starlight = Brush.Parse("#BCFFFBF5");
        for (int i = 0; i < 110; i++)
        {
            var r = 0.35 + random.NextDouble() * 0.82;
            context.DrawEllipse(
                starlight,
                null,
                new Point(random.NextDouble() * w, random.NextDouble() * h * 0.44),
                r,
                r
            );
        }

        var center = new Point(xSun, ySun);
        var halo = new RadialGradientBrush();
        halo.GradientStops.Add(new GradientStop(Color.Parse("#70FFD4C8"), 0));
        halo.GradientStops.Add(new GradientStop(Color.Parse("#00FFCCAF"), 1));
        context.DrawEllipse(halo, null, center, radius * 2.45, radius * 2.45);
        context.DrawEllipse(Gradient(false, (0, "#FFF1DA"), (1, sun)), null, center, radius, radius);
        var cloud = Brush.Parse("#24FFE3EC");
        for (int i = 0; i < 24; i++)
        {
            var length = random.NextDouble() * w * 0.14;
            context.DrawRectangle(
                cloud,
                null,
                new Rect(
                    w * random.NextDouble(),
                    (0.34 + random.NextDouble() * 0.23) * h,
                    length,
                    1 + h * 0.004
                )
            );
        }

        // Draw each ridge and its trees as a single silhouette.
        void Ridge(string color, double bottom, double trees, params (double X, double Y)[] nodes)
        {
            var path = new StreamGeometry();
            using (var shape = path.Open())
            {
                shape.SetFillRule(FillRule.NonZero);
                shape.BeginFigure(new Point(0, bottom), true);
                for (var k = 1; k < nodes.Length; k++)
                {
                    var (x, y) = nodes[k - 1];
                    var (x2, y2) = nodes[k];
                    int count = Math.Max(1, (int)((x2 - x) * w / 4));
                    for (int j = 0; j < count; j++)
                    {
                        double u = (double)j / count;
                        double px = (x + (x2 - x) * u) * w;
                        double py = (y + (y2 - y) * u) * h - random.NextDouble() * 2;
                        shape.LineTo(new Point(px, py));
                        if (trees > 0 && py < bottom - 5)
                        {
                            var height = Math.Min(64, trees) * (0.18 + random.NextDouble() * 0.82);
                            var width = height * 0.19;
                            shape.LineTo(new Point(px - width, py));
                            shape.LineTo(new Point(px - width * .47, py - height * .38));
                            shape.LineTo(new Point(px - width * .75, py - height * .34));
                            shape.LineTo(new Point(px - width * .26, py - height * .64));
                            shape.LineTo(new Point(px - width * .48, py - height * .60));
                            shape.LineTo(new Point(px, py - height));
                            shape.LineTo(new Point(px + width * .48, py - height * .60));
                            shape.LineTo(new Point(px + width * .26, py - height * .64));
                            shape.LineTo(new Point(px + width * .75, py - height * .34));
                            shape.LineTo(new Point(px + width * .47, py - height * .38));
                            shape.LineTo(new Point(px + width, py));
                            shape.LineTo(new Point(px, py));
                        }
                    }
                }
                shape.LineTo(new Point(w, nodes[^1].Y * h));
                shape.LineTo(new Point(w, bottom));
                shape.EndFigure(true);
            }
            context.DrawGeometry(Brush.Parse(color), null, path);
        }

        Ridge(
            ridge,
            horizon,
            0,
            (0, 0.5),
            (0.45, 0.39),
            (0.50, 0.48),
            (0.59, 0.31),
            (0.63, 0.43),
            (0.66, 0.388),
            (0.75, 0.548),
            (0.79, 0.51),
            (0.833, 0.422),
            (0.85, 0.45),
            (0.938, 0.253),
            (1, 0.37)
        );
        Ridge(
            valley,
            horizon,
            0,
            (0, 0.58),
            (0.45, 0.34),
            (0.52, 0.5),
            (0.57, 0.455),
            (0.68, 0.579),
            (0.739, 0.615),
            (0.773, 0.585),
            (0.79, 0.59),
            (0.9, 0.435),
            (0.925, 0.463),
            (1, 0.33)
        );
        Ridge(
            night,
            horizon,
            h * 0.039,
            (0, 0.54),
            (0.49, 0.479),
            (0.60, 0.59),
            (0.69, 0.65),
            (0.80, 0.69),
            (0.94, 0.523),
            (1, 0.467)
        );
        context.DrawRectangle(
            Gradient(false, (0, dusk), (0.42, valley), (1, night)),
            null,
            new Rect(0, horizon, w, h - horizon)
        );
        var ripple = Brush.Parse("#34FFF1D1");
        for (var i = 0; i < 66; i++)
        {
            var v = random.NextDouble();
            var px = xSun + (random.NextDouble() - 0.5) * radius * (1.45 - v);
            var length = 2 + random.NextDouble() * radius * 0.49;
            context.DrawRectangle(
                ripple,
                null,
                new Rect(px - length / 2, horizon + h * v * 0.25, length, 1.15)
            );
        }
        Ridge(
            "#17182E",
            h,
            h * 0.083,
            (0, 0.57),
            (0.487, 0.586),
            (0.57, 0.704),
            (0.621, 0.74),
            (0.694, 0.777),
            (0.715, 1.02),
            (0.86, 1.02),
            (0.88, 0.753),
            (0.953, 0.636),
            (1, 0.542)
        );
        Ridge(
            "#0D0E1B",
            h,
            h * 0.144,
            (0, 0.61),
            (0.423, 0.618),
            (0.586, 0.826),
            (0.69, 0.93),
            (0.79, 1.14),
            (0.915, 0.82),
            (1, 0.69)
        );

        // Keep the text area readable across window sizes.
        context.DrawRectangle(
            Gradient(
                true,
                (0, "#FF151622"),
                (0.26, "#F0151622"),
                (0.46, "#BD151622"),
                (0.68, "#10151622"),
                (1, "#00151622")
            ),
            null,
            bounds
        );
        context.DrawRectangle(
            Gradient(false, (0, "#00101119"), (0.65, "#00101119"), (1, "#66101119")),
            null,
            bounds
        );
    }
}
