using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TahoeDesk.Core.Diagnostics;

namespace TahoeDesk.UI.Widgets;

/// <summary>
/// Renders crisp, macOS-Weather-style multi-color vector icons (sun, moon, clouds, rain, snow, fog, lightning)
/// at any DPI without relying on monochrome Windows Segoe UI Symbol glyphs.
/// </summary>
internal static class WeatherIconBuilder
{
    private static readonly LinearGradientBrush SunBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromRgb(0xFF, 0x95, 0x00), 45));

    private static readonly LinearGradientBrush MoonBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0xA5, 0xB4, 0xFC), Color.FromRgb(0x63, 0x66, 0xF1), 45));

    private static readonly LinearGradientBrush CloudBrightBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xCB, 0xD5, 0xE1), 90));

    private static readonly LinearGradientBrush CloudDarkBrush = Freeze(new LinearGradientBrush(
        Color.FromRgb(0x94, 0xA3, 0xB8), Color.FromRgb(0x64, 0x74, 0x8B), 90));

    private static readonly SolidColorBrush CloudOutlineBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x40, 0x47, 0x55, 0x69)));
    private static readonly SolidColorBrush RainDropBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)));
    private static readonly SolidColorBrush SnowFlakeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x7D, 0xD3, 0xFC)));
    private static readonly SolidColorBrush FogLineBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)));
    private static readonly SolidColorBrush BoltBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFA, 0xCC, 0x15)));

    private static readonly Geometry CloudGeometry = FreezeGeo("M 10,27 L 27,27 A 5.5,5.5 0 0 0 27.5,16.1 A 7.5,7.5 0 0 0 13.4,13.5 A 6.2,6.2 0 0 0 10,27 Z");
    private static readonly Geometry MoonGeometry = FreezeGeo("M 22,6 A 10,10 0 1 0 30,22 A 8,8 0 1 1 22,6 Z");
    private static readonly Geometry BoltGeometry = FreezeGeo("M 19,22 L 14,30 L 18.2,30 L 16.5,35.5 L 23.5,27.5 L 19.3,27.5 Z");

    public static UIElement Create(WeatherConditionKind kind, double sizeDip)
    {
        var canvas = new Canvas { Width = 36, Height = 36 };

        switch (kind)
        {
            case WeatherConditionKind.ClearDay:
                AddSun(canvas, cx: 18, cy: 18, r: 9.5, withRays: true);
                break;

            case WeatherConditionKind.ClearNight:
                AddMoon(canvas, offsetX: 0, offsetY: 2);
                break;

            case WeatherConditionKind.PartlyCloudyDay:
                AddSun(canvas, cx: 23.5, cy: 12.5, r: 6.8, withRays: true);
                AddCloud(canvas, offsetX: -1.5, offsetY: 2.5, scale: 0.96, dark: false);
                break;

            case WeatherConditionKind.PartlyCloudyNight:
                AddMoon(canvas, offsetX: 3, offsetY: -2);
                AddCloud(canvas, offsetX: -1.5, offsetY: 3, scale: 0.94, dark: false);
                break;

            case WeatherConditionKind.Cloudy:
                AddCloud(canvas, offsetX: 3.5, offsetY: -1.5, scale: 0.82, dark: true);
                AddCloud(canvas, offsetX: -1.5, offsetY: 3.5, scale: 0.96, dark: false);
                break;

            case WeatherConditionKind.Fog:
                AddCloud(canvas, offsetX: -1, offsetY: -2, scale: 0.92, dark: false);
                AddFogBar(canvas, 8, 25.5, 20);
                AddFogBar(canvas, 11, 29.5, 16);
                AddFogBar(canvas, 9, 33.5, 14);
                break;

            case WeatherConditionKind.Rain:
                AddCloud(canvas, offsetX: -1, offsetY: -3, scale: 0.94, dark: true);
                AddRainDrop(canvas, 12, 26);
                AddRainDrop(canvas, 18.5, 27.5);
                AddRainDrop(canvas, 25, 26);
                break;

            case WeatherConditionKind.Snow:
                AddCloud(canvas, offsetX: -1, offsetY: -3, scale: 0.94, dark: false);
                AddSnowDot(canvas, 12, 27.5);
                AddSnowDot(canvas, 18.5, 29.5);
                AddSnowDot(canvas, 25, 27.5);
                break;

            case WeatherConditionKind.Thunderstorm:
                AddCloud(canvas, offsetX: -1, offsetY: -4, scale: 0.94, dark: true);
                var bolt = new Path { Data = BoltGeometry, Fill = BoltBrush };
                canvas.Children.Add(bolt);
                break;
        }

        return new Viewbox
        {
            Width = sizeDip,
            Height = sizeDip,
            Stretch = Stretch.Uniform,
            Child = canvas
        };
    }

    private static void AddSun(Canvas canvas, double cx, double cy, double r, bool withRays)
    {
        if (withRays)
        {
            for (int i = 0; i < 8; i++)
            {
                double ang = i * System.Math.PI / 4.0;
                double x1 = cx + (r + 2.2) * System.Math.Cos(ang);
                double y1 = cy + (r + 2.2) * System.Math.Sin(ang);
                double x2 = cx + (r + 4.4) * System.Math.Cos(ang);
                double y2 = cy + (r + 4.4) * System.Math.Sin(ang);
                canvas.Children.Add(new Line
                {
                    X1 = x1,
                    Y1 = y1,
                    X2 = x2,
                    Y2 = y2,
                    Stroke = SunBrush,
                    StrokeThickness = 2.0,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                });
            }
        }

        var disc = new Ellipse { Width = r * 2, Height = r * 2, Fill = SunBrush };
        Canvas.SetLeft(disc, cx - r);
        Canvas.SetTop(disc, cy - r);
        canvas.Children.Add(disc);
    }

    private static void AddMoon(Canvas canvas, double offsetX, double offsetY)
    {
        var moon = new Path { Data = MoonGeometry, Fill = MoonBrush };
        Canvas.SetLeft(moon, offsetX);
        Canvas.SetTop(moon, offsetY);
        canvas.Children.Add(moon);
    }

    private static void AddCloud(Canvas canvas, double offsetX, double offsetY, double scale, bool dark)
    {
        var cloud = new Path
        {
            Data = CloudGeometry,
            Fill = dark ? CloudDarkBrush : CloudBrightBrush,
            Stroke = CloudOutlineBrush,
            StrokeThickness = 0.7,
            RenderTransform = new ScaleTransform(scale, scale)
        };
        Canvas.SetLeft(cloud, offsetX);
        Canvas.SetTop(cloud, offsetY);
        canvas.Children.Add(cloud);
    }

    private static void AddRainDrop(Canvas canvas, double x, double y)
    {
        canvas.Children.Add(new Line
        {
            X1 = x,
            Y1 = y,
            X2 = x - 2.0,
            Y2 = y + 5.2,
            Stroke = RainDropBrush,
            StrokeThickness = 2.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
    }

    private static void AddSnowDot(Canvas canvas, double x, double y)
    {
        var dot = new Ellipse { Width = 3.8, Height = 3.8, Fill = SnowFlakeBrush };
        Canvas.SetLeft(dot, x - 1.9);
        Canvas.SetTop(dot, y - 1.9);
        canvas.Children.Add(dot);
    }

    private static void AddFogBar(Canvas canvas, double x, double y, double width)
    {
        canvas.Children.Add(new Line
        {
            X1 = x,
            Y1 = y,
            X2 = x + width,
            Y2 = y,
            Stroke = FogLineBrush,
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
    }

    private static T Freeze<T>(T brush) where T : Freezable
    {
        brush.Freeze();
        return brush;
    }

    private static Geometry FreezeGeo(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}
