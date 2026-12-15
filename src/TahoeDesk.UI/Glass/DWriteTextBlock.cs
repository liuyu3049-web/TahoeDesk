using System;
using System.Windows;
using System.Windows.Media;

namespace TahoeDesk.UI.Glass;

/// <summary>
/// Lightweight WPF element rendering crisp Atrium-identical DirectWrite + Direct2D Grayscale MiSans text
/// at 1:1 physical device pixels (zero WPF 6-level CFF jaggedness, zero WPF Animated faux-bold bloat).
/// </summary>
public sealed class DWriteTextBlock : FrameworkElement
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty =
        DependencyProperty.Register(nameof(FontSize), typeof(double), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(13.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty =
        DependencyProperty.Register(nameof(FontWeight), typeof(FontWeight), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowHaloProperty =
        DependencyProperty.Register(nameof(ShowHalo), typeof(bool), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TabularFiguresProperty =
        DependencyProperty.Register(nameof(TabularFigures), typeof(bool), typeof(DWriteTextBlock),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontWeight FontWeight
    {
        get => (FontWeight)GetValue(FontWeightProperty);
        set => SetValue(FontWeightProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public bool ShowHalo
    {
        get => (bool)GetValue(ShowHaloProperty);
        set => SetValue(ShowHaloProperty, value);
    }

    public bool TabularFigures
    {
        get => (bool)GetValue(TabularFiguresProperty);
        set => SetValue(TabularFiguresProperty, value);
    }

    private DirectWriteTextRenderer.RenderedText? _rendered;

    private double GetDpiScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return dpi.DpiScaleX > 0.5 ? dpi.DpiScaleX : 1.0;
    }

    private Color ResolveForegroundColor()
    {
        if (Foreground is SolidColorBrush scb)
        {
            Color c = scb.Color;
            byte a = (byte)Math.Clamp(Math.Round(c.A * scb.Opacity), 0, 255);
            return Color.FromArgb(a, c.R, c.G, c.B);
        }
        return Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
    }

    private DirectWriteTextRenderer.RenderedText? EnsureRendered()
    {
        string text = Text;
        if (string.IsNullOrEmpty(text))
        {
            _rendered = null;
            return null;
        }

        _rendered = DirectWriteTextRenderer.Render(
            text,
            FontSize,
            FontWeight.ToOpenTypeWeight(),
            ResolveForegroundColor(),
            ShowHalo,
            TabularFigures,
            GetDpiScale());
        return _rendered;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var r = EnsureRendered();
        if (r is null) return new Size(0, 0);
        return new Size(Math.Min(r.Value.WidthDip, availableSize.Width), Math.Min(r.Value.HeightDip, availableSize.Height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var r = EnsureRendered();
        if (r is null) return;

        // Draw at exact 1:1 device-aligned size with nearest-neighbor (bitmap is already at native monitor DPI!)
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        double x = Math.Round((ActualWidth - r.Value.WidthDip) * 0.5);
        double y = Math.Round((ActualHeight - r.Value.HeightDip) * 0.5);
        dc.DrawImage(r.Value.Bitmap, new Rect(x, y, r.Value.WidthDip, r.Value.HeightDip));
    }
}
