using System;
using System.Windows;
using System.Windows.Media;
using TahoeDesk.Core.Diagnostics;

namespace TahoeDesk.UI.MenuBar;

/// <summary>
/// Pixel-exact WPF vector port of Atrium Desktop's iPhone/macOS 3-band Wi-Fi fan (wifi_glyph.cpp):
/// 78-degree fan, radii [0.37, 0.595, 0.905], filled bottom wedge + two thick round-capped arcs.
/// </summary>
public sealed class AtriumWifiIcon : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(AtriumWifiIcon),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LitStepsProperty =
        DependencyProperty.Register(nameof(LitSteps), typeof(int), typeof(AtriumWifiIcon),
            new FrameworkPropertyMetadata(3, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public int LitSteps
    {
        get => (int)GetValue(LitStepsProperty);
        set => SetValue(LitStepsProperty, value);
    }

    private static readonly StreamGeometry[] UnitPaths = BuildUnitPaths();

    private static StreamGeometry[] BuildUnitPaths()
    {
        const double deg = Math.PI / 180.0;
        const double span = 78.0;
        const double from = 270.0 - span * 0.5;
        double[] radii = [0.37, 0.595, 0.905];
        var result = new StreamGeometry[3];

        static Point Pt(double r, double aDeg) => new(r * Math.Cos(aDeg * deg), 0.5 + r * Math.Sin(aDeg * deg));

        for (int k = 0; k < 3; k++)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                if (k == 0)
                {
                    ctx.BeginFigure(new Point(0, 0.5), isFilled: true, isClosed: true);
                    ctx.LineTo(Pt(radii[k], from), isStroked: true, isSmoothJoin: false);
                    ctx.ArcTo(Pt(radii[k], from + span), new Size(radii[k], radii[k]), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
                }
                else
                {
                    ctx.BeginFigure(Pt(radii[k], from), isFilled: false, isClosed: false);
                    ctx.ArcTo(Pt(radii[k], from + span), new Size(radii[k], radii[k]), 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
                }
            }
            g.Freeze();
            result[k] = g;
        }
        return result;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 4 || h < 4) return;

        double radius = Math.Min(h * 0.86, w * 0.72);
        double cx = w * 0.5;
        double cy = h * 0.5;
        Brush onBrush = Foreground ?? Brushes.White;
        Brush offBrush = onBrush.CloneCurrentValue();
        offBrush.Opacity *= 0.28;
        offBrush.Freeze();

        var xform = new MatrixTransform(radius, 0, 0, radius, cx, cy);
        xform.Freeze();
        dc.PushTransform(xform);
        try
        {
            for (int k = 0; k < 3; k++)
            {
                Brush b = LitSteps >= k + 1 ? onBrush : offBrush;
                double thickness = 0.19 * (k == 0 ? 0.30 : 1.0);
                var pen = new Pen(b, thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                pen.Freeze();
                dc.DrawGeometry(k == 0 ? b : null, pen, UnitPaths[k]);
            }
        }
        finally
        {
            dc.Pop();
        }
    }
}

/// <summary>
/// Pixel-exact WPF vector port of Atrium Desktop's macOS battery glyph (battery_glyph.cpp):
/// 55% faded rounded outer shell + half-clipped rounded nub + full-ink charge bar + XOR charging bolt cutout.
/// </summary>
public sealed class AtriumBatteryIcon : FrameworkElement
{
    private const double Aspect = 2.0;

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(AtriumBatteryIcon),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PercentProperty =
        DependencyProperty.Register(nameof(Percent), typeof(int), typeof(AtriumBatteryIcon),
            new FrameworkPropertyMetadata(100, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsChargingProperty =
        DependencyProperty.Register(nameof(IsCharging), typeof(bool), typeof(AtriumBatteryIcon),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LowBatteryBrushProperty =
        DependencyProperty.Register(nameof(LowBatteryBrush), typeof(Brush), typeof(AtriumBatteryIcon),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)), FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public int Percent
    {
        get => (int)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public bool IsCharging
    {
        get => (bool)GetValue(IsChargingProperty);
        set => SetValue(IsChargingProperty, value);
    }

    public Brush LowBatteryBrush
    {
        get => (Brush)GetValue(LowBatteryBrushProperty);
        set => SetValue(LowBatteryBrushProperty, value);
    }

    private static StreamGeometry BuildBolt(double cx, double cy, double h)
    {
        (double X, double Y)[] pts =
        [
            (0.12, -0.50),
            (-0.27, 0.06),
            (-0.02, 0.06),
            (-0.12, 0.50),
            (0.27, -0.06),
            (0.02, -0.06)
        ];
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(cx + pts[0].X * h, cy + pts[0].Y * h), isFilled: true, isClosed: true);
            for (int i = 1; i < pts.Length; i++)
            {
                ctx.LineTo(new Point(cx + pts[i].X * h, cy + pts[i].Y * h), isStroked: false, isSmoothJoin: false);
            }
        }
        g.Freeze();
        return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double boxW = ActualWidth;
        double boxH = ActualHeight;
        if (boxW < 8 || boxH < 6) return;

        double w = Math.Min(boxW, boxH * Aspect);
        double cx = boxW * 0.5;
        double cy = boxH * 0.5;
        double gap = w * 0.035;
        double nubW = w * 0.065;
        double bodyW = w - gap - nubW;
        double bodyH = w / Aspect;
        double left = cx - w * 0.5;
        double radius = bodyH * 0.30;
        double stroke = Math.Max(1.0, bodyH * 0.115);

        Brush ink = Foreground ?? Brushes.White;
        Brush shellBrush = ink.CloneCurrentValue();
        shellBrush.Opacity *= 0.55;
        shellBrush.Freeze();

        var shellPen = new Pen(shellBrush, stroke);
        shellPen.Freeze();

        var bodyRect = new Rect(left + stroke * 0.5, cy - bodyH * 0.5 + stroke * 0.5, bodyW - stroke, bodyH - stroke);
        dc.DrawRoundedRectangle(null, shellPen, bodyRect, radius, radius);

        // Half-clipped rounded battery terminal nub on the right
        var nubRect = new Rect(left + bodyW + gap - nubW, cy - bodyH * 0.18, nubW * 2.0, bodyH * 0.36);
        var nubClip = new RectangleGeometry(new Rect(left + bodyW + gap, nubRect.Top, nubW, nubRect.Height));
        dc.PushClip(nubClip);
        dc.DrawRoundedRectangle(shellBrush, null, nubRect, nubW, nubW);
        dc.Pop();

        double pad = stroke * 0.5 + Math.Max(1.0, bodyH * 0.10);
        var inner = new Rect(bodyRect.Left + pad, bodyRect.Top + pad, Math.Max(0, bodyRect.Width - pad * 2.0), Math.Max(0, bodyRect.Height - pad * 2.0));
        double level = Math.Clamp(Percent, 0, 100) / 100.0;
        double innerR = Math.Max(0.8, radius - pad);

        Brush fillBrush = (Percent <= 15 && !IsCharging) ? (LowBatteryBrush ?? ink) : ink;
        var litRect = new Rect(inner.Left, inner.Top, inner.Width * level, inner.Height);

        if (!IsCharging)
        {
            if (level > 0 && litRect.Width > 0.2)
            {
                dc.DrawRoundedRectangle(fillBrush, null, litRect, innerR, innerR);
            }
            return;
        }

        // Charging: exact XOR between charge bar and lightning bolt (bolt cut out of charge, drawn where uncharged!)
        var bolt = BuildBolt((bodyRect.Left + bodyRect.Right) * 0.5, cy, bodyH * 0.78);
        if (level <= 0 || litRect.Width <= 0.2)
        {
            dc.DrawGeometry(fillBrush, null, bolt);
            return;
        }

        var chargeGeo = new RectangleGeometry(litRect, innerR, innerR);
        var combined = new CombinedGeometry(GeometryCombineMode.Xor, chargeGeo, bolt);
        dc.DrawGeometry(fillBrush, null, combined);
    }
}

/// <summary>
/// Pixel-exact WPF vector port of Atrium Desktop's macOS Control Center dual-switch icon
/// (menu_bar_paint.cpp:408-412): two rounded capsules with mathematically concentric inner knobs.
/// </summary>
public sealed class AtriumControlCenterIcon : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(AtriumControlCenterIcon),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 8 || h < 8) return;

        Brush ink = Foreground ?? Brushes.White;
        double cx = w * 0.5;
        double cy = h * 0.5;

        const double pillW = 14.0;
        const double pillH = 4.7;
        const double r = pillH * 0.5; // 2.35 DIP exact semicircle ends
        const double gap = 1.8;
        const double stroke = 1.1;
        const double knobR = 1.45;

        double left = cx - pillW * 0.5;
        double topY = cy - gap * 0.5 - pillH;
        double botY = cy + gap * 0.5;

        var pen = new Pen(ink, stroke);
        pen.Freeze();

        // Top switch capsule + exact concentric left knob (center = left + r, topY + r)
        dc.DrawRoundedRectangle(null, pen, new Rect(left, topY, pillW, pillH), r, r);
        dc.DrawEllipse(ink, null, new Point(left + r, topY + r), knobR, knobR);

        // Bottom switch capsule + exact concentric right knob (center = left + pillW - r, botY + r)
        dc.DrawRoundedRectangle(null, pen, new Rect(left, botY, pillW, pillH), r, r);
        dc.DrawEllipse(ink, null, new Point(left + pillW - r, botY + r), knobR, knobR);
    }
}

/// <summary>
/// Crisp SF-Symbols-inspired monochrome Menu Bar weather icon covering all 9 WeatherConditionKind states
/// (ClearDay sun with 8 rays, ClearNight crescent moon, PartlyCloudyDay/Night, Cloudy, Fog, Rain, Snow, Thunderstorm).
/// Uses a normalized 16x16 vector coordinate space so every symbol stays sharp at any DPI.
/// </summary>
public sealed class AtriumWeatherIcon : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(AtriumWeatherIcon),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ConditionProperty =
        DependencyProperty.Register(nameof(Condition), typeof(WeatherConditionKind), typeof(AtriumWeatherIcon),
            new FrameworkPropertyMetadata(WeatherConditionKind.ClearDay, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public WeatherConditionKind Condition
    {
        get => (WeatherConditionKind)GetValue(ConditionProperty);
        set => SetValue(ConditionProperty, value);
    }

    private static readonly Geometry MoonFullGeo = FreezeGeo("M 10.6,2.0 A 5.7,5.7 0 1 0 14.0,11.2 A 4.4,4.4 0 1 1 10.6,2.0 Z");
    private static readonly Geometry MoonMiniGeo = FreezeGeo("M 11.4,1.6 A 3.4,3.4 0 1 0 14.3,6.7 A 2.6,2.6 0 1 1 11.4,1.6 Z");
    private static readonly Geometry CloudCenterGeo = FreezeGeo("M 4.1,12.5 L 12.1,12.5 A 2.7,2.7 0 0 0 12.3,7.1 A 3.7,3.7 0 0 0 5.4,5.9 A 3.0,3.0 0 0 0 4.1,12.5 Z");
    private static readonly Geometry CloudUpperGeo = FreezeGeo("M 4.2,9.3 L 12.0,9.3 A 2.35,2.35 0 0 0 12.2,4.6 A 3.3,3.3 0 0 0 5.9,3.5 A 2.75,2.75 0 0 0 4.2,9.3 Z");
    private static readonly Geometry CloudLowerLeftGeo = FreezeGeo("M 3.3,13.3 L 10.7,13.3 A 2.4,2.4 0 0 0 10.9,8.5 A 3.35,3.35 0 0 0 4.6,7.4 A 2.7,2.7 0 0 0 3.3,13.3 Z");
    private static readonly Geometry BoltGeo = FreezeGeo("M 8.6,8.4 L 5.6,12.4 L 7.8,12.4 L 6.8,15.3 L 10.7,11.0 L 8.4,11.0 Z");

    private static Geometry FreezeGeo(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    private static Pen CreateRoundPen(Brush ink, double thickness)
    {
        var p = new Pen(ink, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        p.Freeze();
        return p;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 6 || h < 6) return;

        double size = Math.Min(w, h);
        double scale = size / 16.0;
        double ox = (w - size) * 0.5;
        double oy = (h - size) * 0.5;

        Brush ink = Foreground ?? Brushes.White;
        Brush softInk = ink.CloneCurrentValue();
        softInk.Opacity *= 0.72;
        softInk.Freeze();

        var xform = new MatrixTransform(scale, 0, 0, scale, ox, oy);
        xform.Freeze();
        dc.PushTransform(xform);
        try
        {
            switch (Condition)
            {
                case WeatherConditionKind.ClearDay:
                {
                    // Classic SF Symbols sun.max.fill: crisp center disc + 8 rounded rays
                    dc.DrawEllipse(ink, null, new Point(8.0, 8.0), 3.35, 3.35);
                    var rayPen = CreateRoundPen(ink, 1.38);
                    for (int i = 0; i < 8; i++)
                    {
                        double rad = i * Math.PI / 4.0;
                        double cos = Math.Cos(rad);
                        double sin = Math.Sin(rad);
                        dc.DrawLine(rayPen,
                            new Point(8.0 + cos * 5.05, 8.0 + sin * 5.05),
                            new Point(8.0 + cos * 6.95, 8.0 + sin * 6.95));
                    }
                    break;
                }

                case WeatherConditionKind.ClearNight:
                    dc.DrawGeometry(ink, null, MoonFullGeo);
                    break;

                case WeatherConditionKind.PartlyCloudyDay:
                {
                    // Upper-right peeking sun with rays + lower-left crisp foreground cloud
                    const double scx = 10.9, scy = 5.4;
                    dc.DrawEllipse(softInk, null, new Point(scx, scy), 2.35, 2.35);
                    var rayPen = CreateRoundPen(softInk, 1.15);
                    double[] rayDegs = [-135, -90, -45, 0, 45];
                    foreach (double deg in rayDegs)
                    {
                        double rad = deg * Math.PI / 180.0;
                        dc.DrawLine(rayPen,
                            new Point(scx + Math.Cos(rad) * 3.55, scy + Math.Sin(rad) * 3.55),
                            new Point(scx + Math.Cos(rad) * 4.65, scy + Math.Sin(rad) * 4.65));
                    }
                    dc.DrawGeometry(ink, null, CloudLowerLeftGeo);
                    break;
                }

                case WeatherConditionKind.PartlyCloudyNight:
                    dc.DrawGeometry(softInk, null, MoonMiniGeo);
                    dc.DrawGeometry(ink, null, CloudLowerLeftGeo);
                    break;

                case WeatherConditionKind.Cloudy:
                    dc.DrawGeometry(ink, null, CloudCenterGeo);
                    break;

                case WeatherConditionKind.Fog:
                {
                    dc.DrawGeometry(ink, null, CloudUpperGeo);
                    var fogPen = CreateRoundPen(softInk, 1.35);
                    dc.DrawLine(fogPen, new Point(2.8, 11.7), new Point(13.2, 11.7));
                    dc.DrawLine(fogPen, new Point(4.4, 14.1), new Point(11.6, 14.1));
                    break;
                }

                case WeatherConditionKind.Rain:
                {
                    dc.DrawGeometry(ink, null, CloudUpperGeo);
                    var rainPen = CreateRoundPen(ink, 1.32);
                    dc.DrawLine(rainPen, new Point(5.2, 11.2), new Point(4.3, 14.2));
                    dc.DrawLine(rainPen, new Point(8.4, 11.6), new Point(7.5, 14.6));
                    dc.DrawLine(rainPen, new Point(11.6, 11.2), new Point(10.7, 14.2));
                    break;
                }

                case WeatherConditionKind.Snow:
                    dc.DrawGeometry(ink, null, CloudUpperGeo);
                    dc.DrawEllipse(ink, null, new Point(4.8, 12.1), 1.05, 1.05);
                    dc.DrawEllipse(ink, null, new Point(8.1, 13.7), 1.05, 1.05);
                    dc.DrawEllipse(ink, null, new Point(11.4, 12.1), 1.05, 1.05);
                    break;

                case WeatherConditionKind.Thunderstorm:
                    dc.DrawGeometry(ink, null, CloudUpperGeo);
                    dc.DrawGeometry(ink, null, BoltGeo);
                    break;
            }
        }
        finally
        {
            dc.Pop();
        }
    }
}
