using System;
using System.Windows;
using System.Windows.Media;

namespace TahoeDesk.UI.Dock;

/// <summary>
/// Ultra-lightweight visual-only Liquid Glass capsule rim + outer-only soft shadow + exact-capsule hit-test surface.
/// IMPORTANT: Shadow is strictly excluded from the capsule interior (zero dark muddy tint over bright wallpaper glass!)
/// and animates via InvalidateVisual() with ZERO WPF Measure/Arrange layout passes.
/// </summary>
public sealed class DockCapsuleRim : FrameworkElement
{
    private static readonly Brush DarkTopGlossBrush;
    private static readonly Brush LightTopGlossBrush;
    private static readonly Pen DarkRimPen;
    private static readonly Pen LightRimPen;

    static DockCapsuleRim()
    {
        var darkGloss = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0.0),
                new(Color.FromArgb(0x02, 0xFF, 0xFF, 0xFF), 0.50),
                new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0)
            },
            new Point(0, 0),
            new Point(0, 1));
        darkGloss.Freeze();
        DarkTopGlossBrush = darkGloss;

        var lightGloss = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF), 0.0),
                new(Color.FromArgb(0x04, 0xFF, 0xFF, 0xFF), 0.42),
                new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0)
            },
            new Point(0, 0),
            new Point(0, 1));
        lightGloss.Freeze();
        LightTopGlossBrush = lightGloss;

        // Crisp luminous Liquid Glass edge bevel (zero dark gray border over clouds!)
        var darkBorderBrush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 0.0),
                new(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF), 0.50),
                new(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 1.0)
            },
            new Point(0, 0),
            new Point(0.25, 1));
        darkBorderBrush.Freeze();
        DarkRimPen = new Pen(darkBorderBrush, 1.0);
        DarkRimPen.Freeze();

        var lightBorderBrush = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF), 0.0),
                new(Color.FromArgb(0x28, 0x00, 0x00, 0x00), 0.55),
                new(Color.FromArgb(0x22, 0x00, 0x00, 0x00), 1.0)
            },
            new Point(0, 0),
            new Point(0.25, 1));
        lightBorderBrush.Freeze();
        LightRimPen = new Pen(lightBorderBrush, 1.0);
        LightRimPen.Freeze();
    }

    private Rect _capsuleRect = new(0, 0, 360, 70);
    private double _radius = 22.0;
    private bool _isDarkMode = true;

    public void UpdateCapsule(double left, double width, double height, double radius, bool isDarkMode)
    {
        if (Math.Abs(_capsuleRect.X - left) < 0.15
            && Math.Abs(_capsuleRect.Width - width) < 0.15
            && Math.Abs(_capsuleRect.Height - height) < 0.15
            && Math.Abs(_radius - radius) < 0.1
            && _isDarkMode == isDarkMode)
        {
            return;
        }

        _capsuleRect = new Rect(left, 0, Math.Max(1, width), Math.Max(1, height));
        _radius = radius;
        _isDarkMode = isDarkMode;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_capsuleRect.Width < 2 || _capsuleRect.Height < 2) return;

        // Single razor-clean Liquid Glass specular sheen + crisp 1px edge bevel
        // (No stacked concentric outer stroke rings that look like overlapping double borders on light backgrounds!)
        var fill = _isDarkMode ? DarkTopGlossBrush : LightTopGlossBrush;
        var pen = _isDarkMode ? DarkRimPen : LightRimPen;
        var insetRect = new Rect(_capsuleRect.X + 0.5, _capsuleRect.Y + 0.5, Math.Max(1, _capsuleRect.Width - 1.0), Math.Max(1, _capsuleRect.Height - 1.0));
        dc.DrawRoundedRectangle(fill, pen, insetRect, Math.Max(1, _radius - 0.5), Math.Max(1, _radius - 0.5));
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        var p = hitTestParameters.HitPoint;
        if (p.X >= _capsuleRect.Left - 2 && p.X <= _capsuleRect.Right + 2
            && p.Y >= _capsuleRect.Top - 6 && p.Y <= _capsuleRect.Bottom + 4)
        {
            return new PointHitTestResult(this, p);
        }
        return null;
    }
}
