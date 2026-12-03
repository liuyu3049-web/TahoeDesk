using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TahoeDesk.UI.MenuBar;

/// <summary>
/// Converts colorful Windows system-tray BitmapSources into uniform, authentic macOS Menu Bar
/// monochrome template silhouettes (pure white on transparent/dark bars, crisp dark on light frosted bars).
/// Automatically handles BOTH transparent-background silhouette icons (e.g. FlClash, Codex, Butterfly)
/// AND solid-background square app tiles (e.g. WeChat, Antigravity, 中建通) by keying out the
/// dominant tile background and preserving the crisp anti-aliased inner glyph!
/// </summary>
internal static class MenuBarMonochromeIconConverter
{
    private static readonly Dictionary<(int SourceHash, bool UseDarkInk), BitmapSource> Cache = new();

    public static BitmapSource Convert(BitmapSource source, bool useDarkInk)
    {
        var key = (RuntimeHelpers.GetHashCode(source), useDarkInk);
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (Cache.Count > 128)
        {
            Cache.Clear();
        }

        try
        {
            var bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0) return source;

            int stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            int minX = w, maxX = -1, minY = h, maxY = -1;
            int opaqueCount = 0;

            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    byte a = pixels[row + x * 4 + 3];
                    if (a >= 96)
                    {
                        opaqueCount++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (opaqueCount == 0 || maxX < minX || maxY < minY)
            {
                return source;
            }

            int bbW = maxX - minX + 1;
            int bbH = maxY - minY + 1;
            double fillRatio = (double)opaqueCount / Math.Max(1, bbW * bbH);

            byte inkR = useDarkInk ? (byte)0x14 : (byte)0xFF;
            byte inkG = useDarkInk ? (byte)0x16 : (byte)0xFF;
            byte inkB = useDarkInk ? (byte)0x1C : (byte)0xFF;

            var output = new byte[pixels.Length];
            bool usedGlyphExtraction = false;

            // Filled square/rounded-square app tiles (e.g. WeChat green tile, Antigravity white tile, 中建通 blue tile):
            // detect dominant tile background color along inner perimeter and extract the contrasting inner glyph!
            if (fillRatio >= 0.72 && bbW >= 8 && bbH >= 8)
            {
                var (hasBg, bgR, bgG, bgB) = EstimateTileBackgroundColor(pixels, stride, minX, maxX, minY, maxY);
                if (hasBg)
                {
                    int glyphPixels = 0;
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        byte a = pixels[i + 3];
                        if (a < 8) continue;

                        int db = pixels[i] - bgB;
                        int dg = pixels[i + 1] - bgG;
                        int dr = pixels[i + 2] - bgR;
                        double dist = Math.Sqrt(dr * dr + dg * dg + db * db);

                        if (dist > 34.0)
                        {
                            double t = Math.Clamp((dist - 34.0) / 56.0, 0.0, 1.0);
                            // Smoothstep for silky anti-aliased glyph edges
                            double factor = t * t * (3.0 - 2.0 * t);
                            byte outA = (byte)Math.Clamp(Math.Round(a * factor), 0, 255);
                            if (outA >= 48) glyphPixels++;
                            output[i] = (byte)(inkB * outA / 255);
                            output[i + 1] = (byte)(inkG * outA / 255);
                            output[i + 2] = (byte)(inkR * outA / 255);
                            output[i + 3] = outA;
                        }
                    }

                    // Ensure we actually extracted a meaningful inner symbol (not a featureless solid dot)
                    if (glyphPixels >= Math.Max(6, opaqueCount / 28))
                    {
                        usedGlyphExtraction = true;
                    }
                }
            }

            if (!usedGlyphExtraction)
            {
                // Transparent-background silhouette icon: preserve original alpha mask in pure monochrome ink!
                Array.Clear(output);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte a = pixels[i + 3];
                    if (a == 0) continue;
                    output[i] = (byte)(inkB * a / 255);
                    output[i + 1] = (byte)(inkG * a / 255);
                    output[i + 2] = (byte)(inkR * a / 255);
                    output[i + 3] = a;
                }
            }

            // Tight-crop the final visible glyph into a centered normalized square so background-keyed
            // tile icons (WeChat, 中建通, Antigravity) render at the EXACT same optical size as silhouette icons!
            int gMinX = w, gMaxX = -1, gMinY = h, gMaxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (output[row + x * 4 + 3] >= 36)
                    {
                        if (x < gMinX) gMinX = x;
                        if (x > gMaxX) gMaxX = x;
                        if (y < gMinY) gMinY = y;
                        if (y > gMaxY) gMaxY = y;
                    }
                }
            }

            WriteableBitmap wb;
            if (gMaxX >= gMinX && gMaxY >= gMinY)
            {
                int gW = gMaxX - gMinX + 1;
                int gH = gMaxY - gMinY + 1;
                int side = Math.Max(gW, gH);
                int outSize = side + 2; // 1px transparent safety margin for crisp bilinear filtering
                int outStride = outSize * 4;
                var normalized = new byte[outStride * outSize];
                int dstOffX = 1 + (side - gW) / 2;
                int dstOffY = 1 + (side - gH) / 2;

                for (int y = 0; y < gH; y++)
                {
                    Buffer.BlockCopy(
                        output, (gMinY + y) * stride + gMinX * 4,
                        normalized, (dstOffY + y) * outStride + dstOffX * 4,
                        gW * 4);
                }

                wb = new WriteableBitmap(outSize, outSize, 96, 96, PixelFormats.Pbgra32, null);
                wb.WritePixels(new Int32Rect(0, 0, outSize, outSize), normalized, outStride, 0);
            }
            else
            {
                wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
                wb.WritePixels(new Int32Rect(0, 0, w, h), output, stride, 0);
            }

            wb.Freeze();
            Cache[key] = wb;
            return wb;
        }
        catch
        {
            return source;
        }
    }

    private static (bool Found, byte R, byte G, byte B) EstimateTileBackgroundColor(
        byte[] pixels, int stride, int minX, int maxX, int minY, int maxY)
    {
        // Bucket quantized RGB (4-bit per channel) along the inset perimeter ring of the bounding box
        var buckets = new Dictionary<int, (int Count, long SumR, long SumG, long SumB)>();
        int insetX = Math.Max(1, (maxX - minX) / 8);
        int insetY = Math.Max(1, (maxY - minY) / 8);

        void Sample(int x, int y)
        {
            int idx = y * stride + x * 4;
            byte a = pixels[idx + 3];
            if (a < 200) return;
            byte b = pixels[idx];
            byte g = pixels[idx + 1];
            byte r = pixels[idx + 2];
            int bucket = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            if (buckets.TryGetValue(bucket, out var entry))
            {
                buckets[bucket] = (entry.Count + 1, entry.SumR + r, entry.SumG + g, entry.SumB + b);
            }
            else
            {
                buckets[bucket] = (1, r, g, b);
            }
        }

        int topY = Math.Min(maxY, minY + insetY);
        int botY = Math.Max(minY, maxY - insetY);
        int leftX = Math.Min(maxX, minX + insetX);
        int rightX = Math.Max(minX, maxX - insetX);

        for (int x = leftX; x <= rightX; x++)
        {
            Sample(x, topY);
            Sample(x, botY);
        }
        for (int y = topY; y <= botY; y++)
        {
            Sample(leftX, y);
            Sample(rightX, y);
        }

        int bestCount = 0;
        long bestR = 0, bestG = 0, bestB = 0;
        int totalSamples = 0;
        foreach (var kv in buckets.Values)
        {
            totalSamples += kv.Count;
            if (kv.Count > bestCount)
            {
                bestCount = kv.Count;
                bestR = kv.SumR;
                bestG = kv.SumG;
                bestB = kv.SumB;
            }
        }

        if (bestCount < 4 || totalSamples == 0 || (double)bestCount / totalSamples < 0.32)
        {
            return (false, 0, 0, 0);
        }

        return (true, (byte)(bestR / bestCount), (byte)(bestG / bestCount), (byte)(bestB / bestCount));
    }
}
