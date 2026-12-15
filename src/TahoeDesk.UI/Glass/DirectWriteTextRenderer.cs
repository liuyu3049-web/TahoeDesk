using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Vortice.WIC;
using D2D = Vortice.Direct2D1;
using DW = Vortice.DirectWrite;

namespace TahoeDesk.UI.Glass;

/// <summary>
/// Native Direct2D + DirectWrite text rasterizer matching Atrium Desktop's exact ui_font.cpp / canvas.cpp pipeline:
/// - Loads bundled MiSans-Medium (380), MiSans-Demibold (450), MiSans-Semibold (520) via IDWriteFactory5
/// - Renders with D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE (full 256-level DirectWrite gamma-corrected AA —
///   ZERO WPF 6-level Fixed stair-stepping and ZERO WPF Animated CFF faux-bold bloat!)
/// - Optional 1px Atrium-style contrast halo beneath light text on transparent glass/wallpaper
/// - Thread-safe small LRU cache (0 Hz idle CPU, 1:1 physical-pixel frozen Pbgra32 BitmapSource).
/// </summary>
public static class DirectWriteTextRenderer
{
    private readonly record struct CacheKey(
        string Text,
        int FontSizeTenths,
        int OpenTypeWeight,
        uint Argb,
        bool ShowHalo,
        bool TabularFigures,
        int DpiPct);

    public readonly record struct RenderedText(
        BitmapSource Bitmap,
        double WidthDip,
        double HeightDip);

    private static readonly object Gate = new();
    private static readonly Dictionary<CacheKey, RenderedText> Cache = new();
    private static readonly LinkedList<CacheKey> Lru = new();
    private const int MaxCacheEntries = 128;

    private static bool _initialized;
    private static ID2D1Factory1? _d2dFactory;
    private static IDWriteFactory5? _dwriteFactory;
    private static IWICImagingFactory? _wicFactory;
    private static IDWriteFontCollection1? _miSansCollection;
    private static IDWriteTypography? _tabularTypography;
    private static string _fontFamilyName = "Segoe UI Variable Text";

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            _d2dFactory = D2D.D2D1.D2D1CreateFactory<ID2D1Factory1>(D2D.FactoryType.SingleThreaded);
            _dwriteFactory = DW.DWrite.DWriteCreateFactory<IDWriteFactory5>(DW.FactoryType.Shared);
            _wicFactory = new IWICImagingFactory();

            TryLoadBundledMiSans();

            _tabularTypography = _dwriteFactory.CreateTypography();
            _tabularTypography.AddFontFeature(new FontFeature { NameTag = FontFeatureTag.TabularFigures, Parameter = 1 });
        }
        catch
        {
            // Graceful fallback handled by caller if Direct2D/DirectWrite unavailable
        }
    }

    private static void TryLoadBundledMiSans()
    {
        if (_dwriteFactory is null) return;
        try
        {
            string fontsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");
            string[] files = ["MiSans-Medium.otf", "MiSans-Demibold.otf", "MiSans-Semibold.otf"];
            var existing = new List<string>(files.Length);
            foreach (string f in files)
            {
                string full = Path.Combine(fontsDir, f);
                if (File.Exists(full)) existing.Add(full);
            }
            if (existing.Count == 0) return;

            using var builder = _dwriteFactory.CreateFontSetBuilder();
            foreach (string path in existing)
            {
                using var fontFile = _dwriteFactory.CreateFontFileReference(path);
                builder.AddFontFile(fontFile);
            }
            using var fontSet = builder.CreateFontSet();
            var collection = _dwriteFactory.CreateFontCollectionFromFontSet(fontSet);
            if (collection.FindFamilyName("MiSans", out _))
            {
                _miSansCollection = collection;
                _fontFamilyName = "MiSans";
            }
            else
            {
                collection.Dispose();
            }
        }
        catch { }
    }

    private static DW.FontWeight MapWeight(int wpfWeight)
    {
        // Exact Atrium ui_font.cpp:128-131 weight mapping when MiSans is loaded!
        if (_miSansCollection is not null)
        {
            if (wpfWeight <= 400) return (DW.FontWeight)380;
            if (wpfWeight <= 500) return (DW.FontWeight)450;
            return (DW.FontWeight)520;
        }
        return (DW.FontWeight)Math.Clamp(wpfWeight, 100, 900);
    }

    public static RenderedText? Render(
        string text,
        double fontSizeDip,
        int wpfFontWeight,
        System.Windows.Media.Color foreground,
        bool showHalo,
        bool tabularFigures,
        double dpiScale)
    {
        if (string.IsNullOrEmpty(text)) return null;

        double scale = Math.Clamp(dpiScale, 1.0, 4.0);
        int dpiPct = (int)Math.Round(scale * 100.0);
        uint argb = ((uint)foreground.A << 24) | ((uint)foreground.R << 16) | ((uint)foreground.G << 8) | foreground.B;
        var key = new CacheKey(
            text,
            (int)Math.Round(fontSizeDip * 10.0),
            wpfFontWeight,
            argb,
            showHalo,
            tabularFigures,
            dpiPct);

        lock (Gate)
        {
            if (Cache.TryGetValue(key, out var hit))
            {
                return hit;
            }

            EnsureInitialized();
            if (_d2dFactory is null || _dwriteFactory is null || _wicFactory is null)
            {
                return null;
            }

            try
            {
                float fontSizePx = (float)(fontSizeDip * scale);
                DW.FontWeight dwWeight = MapWeight(wpfFontWeight);
                string locale = _miSansCollection is not null ? "zh-cn" : string.Empty;

                using var format = _dwriteFactory.CreateTextFormat(
                    _fontFamilyName,
                    _miSansCollection,
                    dwWeight,
                    DW.FontStyle.Normal,
                    DW.FontStretch.Normal,
                    fontSizePx,
                    locale);
                format.WordWrapping = WordWrapping.NoWrap;
                format.TextAlignment = TextAlignment.Leading;
                format.ParagraphAlignment = ParagraphAlignment.Center;

                using var layout = _dwriteFactory.CreateTextLayout(text, format, 4096f, 256f);
                if (tabularFigures && _tabularTypography is not null)
                {
                    layout.SetTypography(_tabularTypography, new TextRange(0, (uint)text.Length));
                }

                var metrics = layout.Metrics;
                int padX = Math.Max(1, (int)Math.Ceiling(scale));
                int padY = Math.Max(1, (int)Math.Ceiling(scale * 1.2));
                int pxW = Math.Clamp((int)Math.Ceiling(metrics.WidthIncludingTrailingWhitespace) + padX * 2, 2, 2048);
                int pxH = Math.Clamp((int)Math.Ceiling(metrics.Height) + padY * 2, 2, 256);

                using var wicBmp = _wicFactory.CreateBitmap((uint)pxW, (uint)pxH, Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapCreateCacheOption.CacheOnLoad);
                var rtProps = new RenderTargetProperties
                {
                    Type = RenderTargetType.Default,
                    PixelFormat = new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                    DpiX = 96f,
                    DpiY = 96f
                };

                using var rt = _d2dFactory.CreateWicBitmapRenderTarget(wicBmp, rtProps);
                rt.TextAntialiasMode = D2D.TextAntialiasMode.Grayscale;

                float drawY = (pxH - metrics.Height) * 0.5f - metrics.Top;
                rt.BeginDraw();
                rt.Clear(new Color4(0f, 0f, 0f, 0f));

                // Atrium-style crisp 1px contrast halo strictly behind bright text on transparent wallpaper (zero blur!)
                bool isLightInk = (0.299 * foreground.R + 0.587 * foreground.G + 0.114 * foreground.B) > 150.0;
                if (showHalo && isLightInk)
                {
                    float haloOffset = MathF.Max(1.0f, (float)(scale * 0.65));
                    using var haloBrush = rt.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.30f * (foreground.A / 255f)));
                    rt.DrawTextLayout(new Vector2(padX, drawY + haloOffset), layout, haloBrush, DrawTextOptions.None);
                }

                using (var textBrush = rt.CreateSolidColorBrush(new Color4(
                    foreground.R / 255f,
                    foreground.G / 255f,
                    foreground.B / 255f,
                    foreground.A / 255f)))
                {
                    rt.DrawTextLayout(new Vector2(padX, drawY), layout, textBrush, DrawTextOptions.None);
                }

                rt.EndDraw();

                int stride = pxW * 4;
                byte[] pixels = new byte[stride * pxH];
                wicBmp.CopyPixels((uint)stride, pixels);

                double dpi = 96.0 * scale;
                var bmpSource = BitmapSource.Create(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32, null, pixels, stride);
                bmpSource.Freeze();

                var result = new RenderedText(bmpSource, pxW / scale, pxH / scale);
                Cache[key] = result;
                Lru.AddLast(key);
                while (Lru.Count > MaxCacheEntries && Lru.First is { } oldest)
                {
                    Cache.Remove(oldest.Value);
                    Lru.RemoveFirst();
                }
                return result;
            }
            catch
            {
                return null;
            }
        }
    }
}
