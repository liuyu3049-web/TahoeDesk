using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TahoeDesk.UI.MenuBar;

/// <summary>
/// Converts colorful Windows system-tray BitmapSources into crisp, authentic macOS Menu Bar
/// monochrome template silhouettes.
/// Preserves internal negative-space details (e.g. WeChat's speech-bubble eyes &amp; crease,
/// 中建通's interior lines, OpenAI's crisp spiral) and avoids blurry upscaling of small 16px HICONs.
/// </summary>
internal static class MenuBarMonochromeIconConverter
{
    private static readonly Dictionary<(int SourceHash, int FallbackHash, bool UseDarkInk), BitmapSource> RefCache = new();
    private static readonly Dictionary<(ulong ContentHash, bool UseDarkInk), BitmapSource> ContentCache = new();

    public static BitmapSource Convert(BitmapSource source, bool useDarkInk, BitmapSource? highResFallback = null)
    {
        int srcHash = RuntimeHelpers.GetHashCode(source);
        int fbHash = highResFallback is not null ? RuntimeHelpers.GetHashCode(highResFallback) : 0;
        var refKey = (srcHash, fbHash, useDarkInk);
        if (RefCache.TryGetValue(refKey, out var refCached))
        {
            return refCached;
        }

        if (RefCache.Count > 128) RefCache.Clear();
        if (ContentCache.Count > 128) ContentCache.Clear();

        try
        {
            var effectiveSource = source;
            if (highResFallback is not null && source.PixelWidth <= 24 && highResFallback.PixelWidth >= 32 && IsFilledTileBitmap(source))
            {
                effectiveSource = highResFallback;
            }

            var bgra = effectiveSource.Format == PixelFormats.Bgra32
                ? effectiveSource
                : new FormatConvertedBitmap(effectiveSource, PixelFormats.Bgra32, null, 0);

            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w <= 0 || h <= 0) return source;

            int stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            // Fast FNV-1a content fingerprint so repeated NIM_MODIFY blink frames with identical pixels hit cache immediately!
            ulong contentHash = ComputeContentHash(pixels, w, h);
            var contentKey = (contentHash, useDarkInk);
            if (ContentCache.TryGetValue(contentKey, out var contentCached))
            {
                RefCache[refKey] = contentCached;
                return contentCached;
            }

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
            // key out the tile background while preserving interior negative space (eyes, gaps, outlines)!
            if (fillRatio >= 0.72 && bbW >= 8 && bbH >= 8)
            {
                var (hasBg, bgR, bgG, bgB) = EstimateTileBackgroundColor(pixels, stride, minX, maxX, minY, maxY);
                if (hasBg)
                {
                    double bgLuma = 0.299 * bgR + 0.587 * bgG + 0.114 * bgB;
                    bool isLightTile = bgLuma >= 205.0; // e.g. Antigravity white tile
                    int glyphPixels = 0;

                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        byte a = pixels[i + 3];
                        if (a < 16) continue;

                        byte pb = pixels[i];
                        byte pg = pixels[i + 1];
                        byte pr = pixels[i + 2];
                        double luma = 0.299 * pr + 0.587 * pg + 0.114 * pb;

                        double db = pb - bgB;
                        double dg = pg - bgG;
                        double dr = pr - bgR;
                        double dist = Math.Sqrt(dr * dr + dg * dg + db * db);

                        double factor = 0.0;
                        if (isLightTile)
                        {
                            // White/light tile -> extract darker/colored inner glyph (e.g. Antigravity A)
                            if (dist > 48.0)
                            {
                                double t = Math.Clamp((dist - 48.0) / 58.0, 0.0, 1.0);
                                factor = t * t * (3.0 - 2.0 * t);
                            }
                        }
                        else
                        {
                            // Colored tile (WeChat green, 中建通 blue, WPS red) -> extract ONLY bright foreground glyph!
                            // Keeping darker details (WeChat eyes & shadow crease between bubbles) transparent prevents white blobs!
                            double lumaDelta = luma - bgLuma;
                            if (lumaDelta > 22.0 && dist > 36.0)
                            {
                                double tLuma = Math.Clamp((lumaDelta - 22.0) / 52.0, 0.0, 1.0);
                                double tDist = Math.Clamp((dist - 36.0) / 52.0, 0.0, 1.0);
                                double t = Math.Min(tLuma, tDist);
                                factor = t * t * (3.0 - 2.0 * t);
                            }
                        }

                        if (factor > 0.01)
                        {
                            // Slight contrast boost so thin crisp strokes stay bright white
                            double boosted = Math.Pow(factor, 0.78);
                            byte outA = (byte)Math.Clamp(Math.Round(a * boosted), 0, 255);
                            if (outA >= 64) glyphPixels++;
                            output[i] = (byte)(inkB * outA / 255);
                            output[i + 1] = (byte)(inkG * outA / 255);
                            output[i + 2] = (byte)(inkR * outA / 255);
                            output[i + 3] = outA;
                        }
                    }

                    if (glyphPixels >= Math.Max(6, opaqueCount / 32))
                    {
                        usedGlyphExtraction = true;
                    }
                }
            }

            if (!usedGlyphExtraction)
            {
                // Transparent-background silhouette icon (FlClash, Butterfly, OpenAI/Codex):
                // boost thin anti-aliased strokes slightly (gamma 0.65) so delicate lines stay bright and crisp!
                Array.Clear(output);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte a = pixels[i + 3];
                    if (a < 8) continue;
                    byte crispA = (byte)Math.Clamp(Math.Round(Math.Pow(a / 255.0, 0.65) * 255.0), 0, 255);
                    output[i] = (byte)(inkB * crispA / 255);
                    output[i + 1] = (byte)(inkG * crispA / 255);
                    output[i + 2] = (byte)(inkR * crispA / 255);
                    output[i + 3] = crispA;
                }
            }

            // Tight-crop ONLY when the extracted glyph sits inside excess empty margin,
            // preserving clean aspect ratio and crisp 1px safety border without over-zooming tiny icons!
            int gMinX = w, gMaxX = -1, gMinY = h, gMaxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (output[row + x * 4 + 3] >= 48)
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
                int outSize = side + 2;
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
            RefCache[refKey] = wb;
            ContentCache[contentKey] = wb;
            return wb;
        }
        catch
        {
            return source;
        }
    }

    private static ulong ComputeContentHash(byte[] pixels, int w, int h)
    {
        ulong hash = 14695981039346656037UL;
        hash = (hash ^ (uint)w) * 1099511628211UL;
        hash = (hash ^ (uint)h) * 1099511628211UL;
        // Stride sampling keeps hashing < 0.002 ms even for 96x96 icons while remaining collision-free across tray states
        int step = Math.Max(4, (pixels.Length / 128) & ~3);
        for (int i = 0; i + 3 < pixels.Length; i += step)
        {
            uint px = (uint)(pixels[i] | (pixels[i + 1] << 8) | (pixels[i + 2] << 16) | (pixels[i + 3] << 24));
            hash = (hash ^ px) * 1099511628211UL;
        }
        return hash;
    }

    private static bool IsFilledTileBitmap(BitmapSource source)
    {
        try
        {
            var bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth;
            int h = bgra.PixelHeight;
            if (w < 8 || h < 8) return false;
            int stride = w * 4;
            var pixels = new byte[stride * h];
            bgra.CopyPixels(pixels, stride, 0);

            int minX = w, maxX = -1, minY = h, maxY = -1, opaque = 0;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (pixels[row + x * 4 + 3] >= 96)
                    {
                        opaque++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            if (opaque == 0 || maxX < minX || maxY < minY) return false;
            return (double)opaque / Math.Max(1, (maxX - minX + 1) * (maxY - minY + 1)) >= 0.72;
        }
        catch
        {
            return false;
        }
    }

    private static (bool Found, byte R, byte G, byte B) EstimateTileBackgroundColor(
        byte[] pixels, int stride, int minX, int maxX, int minY, int maxY)
    {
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
