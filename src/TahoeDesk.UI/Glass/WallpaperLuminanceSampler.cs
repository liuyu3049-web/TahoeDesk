using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Glass;

namespace TahoeDesk.UI.Glass;

public static class WallpaperLuminanceSampler
{
    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private static readonly object Gate = new();
    private static string? _cachedPath;
    private static DateTime _cachedWriteUtc;
    private static bool _cachedDarkInk;
    private static float _cachedTopLeftLuma = 0.25f;
    private static float _cachedTopRightLuma = 0.25f;
    private static byte[]? _cachedThumbnailBgra;
    private static int _cachedThumbW;
    private static int _cachedThumbH;
    private static Color _cachedAccentColor = Color.FromRgb(0x4A, 0x80, 0xD8);
    private static long _lastStatCheckMs;
    private static int _refreshInFlight;

    public static Color GetWallpaperAccentColor()
    {
        TriggerBackgroundRefreshIfStale();
        return _cachedAccentColor;
    }

    public static (float LeftLuma, float RightLuma) GetTopBarSegmentedLuminance()
    {
        TriggerBackgroundRefreshIfStale();
        lock (Gate)
        {
            return (_cachedTopLeftLuma, _cachedTopRightLuma);
        }
    }

    /// <summary>
    /// Samples average Rec.709 luminance [0..1] for an arbitrary normalized desktop rectangle
    /// (used by transparent Menu Bar segments and Glass Desktop Widgets).
    /// </summary>
    public static float SampleNormalizedRegionLuminance(double leftRatio, double topRatio, double widthRatio, double heightRatio, float fallback = 0.35f)
    {
        byte[]? pixels;
        int w, h;
        lock (Gate)
        {
            pixels = _cachedThumbnailBgra;
            w = _cachedThumbW;
            h = _cachedThumbH;
        }
        if (pixels is null || w <= 0 || h <= 0)
        {
            // Populate synchronously once (~4 ms) so Glass widgets never lock onto a wrong fallback ink on startup!
            ShouldUseDarkInkForTopBar();
            lock (Gate)
            {
                pixels = _cachedThumbnailBgra;
                w = _cachedThumbW;
                h = _cachedThumbH;
            }
        }
        else
        {
            TriggerBackgroundRefreshIfStale();
        }
        if (pixels is null || w <= 0 || h <= 0) return fallback;

        int x0 = Math.Clamp((int)Math.Floor(leftRatio * w), 0, w - 1);
        int x1 = Math.Clamp((int)Math.Ceiling((leftRatio + widthRatio) * w), x0 + 1, w);
        int y0 = Math.Clamp((int)Math.Floor(topRatio * h), 0, h - 1);
        int y1 = Math.Clamp((int)Math.Ceiling((topRatio + heightRatio) * h), y0 + 1, h);

        double lumaSum = 0;
        int count = 0;
        int stride = w * 4;
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int idx = row + x * 4;
                lumaSum += AdaptiveInkClassifier.Luminance(pixels[idx + 2], pixels[idx + 1], pixels[idx]);
                count++;
            }
        }
        return count > 0 ? (float)(lumaSum / count) : fallback;
    }

    public static void InvalidateCache()
    {
        lock (Gate)
        {
            _lastStatCheckMs = 0;
            _cachedPath = null;
        }
        TriggerBackgroundRefreshIfStale();
    }

    private static void TriggerBackgroundRefreshIfStale()
    {
        long now = Environment.TickCount64;
        if (_cachedPath is not null && (now - _lastStatCheckMs) < 15_000) return;
        if (System.Threading.Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0) return;
        _lastStatCheckMs = now;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { ShouldUseDarkInkForTopBar(); }
            finally { System.Threading.Interlocked.Exchange(ref _refreshInFlight, 0); }
        });
    }

    public static bool ShouldUseDarkInkForTopBar()
    {
        try
        {
            var sb = new StringBuilder(512);
            if (!SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            {
                return _cachedDarkInk;
            }

            string path = sb.ToString().Trim('\0', ' ');
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return _cachedDarkInk;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(path);
            lock (Gate)
            {
                _lastStatCheckMs = Environment.TickCount64;
                if (string.Equals(_cachedPath, path, StringComparison.OrdinalIgnoreCase) && _cachedWriteUtc == writeUtc)
                {
                    return _cachedDarkInk;
                }
            }

            // Read with FileShare.ReadWrite | FileShare.Delete so Wallpaper Engine never gets locked or crashed!
            byte[] fileBytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fileBytes = new byte[fs.Length];
                fs.ReadExactly(fileBytes);
            }

            using var ms = new MemoryStream(fileBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = 160;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            var bgra = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth;
            int totalH = bgra.PixelHeight;
            int h = Math.Max(1, (int)Math.Ceiling(totalH * 0.04));
            int stride = w * 4;
            var allPixels = new byte[stride * totalH];
            bgra.CopyPixels(new System.Windows.Int32Rect(0, 0, w, totalH), allPixels, stride, 0);

            long sumR = 0, sumG = 0, sumB = 0;
            double leftLumaSum = 0, rightLumaSum = 0;
            int leftCount = 0, rightCount = 0;
            int halfW = Math.Max(1, w / 2);
            int count = w * h;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    byte b = allPixels[i];
                    byte g = allPixels[i + 1];
                    byte r = allPixels[i + 2];
                    sumB += b;
                    sumG += g;
                    sumR += r;
                    float lum = AdaptiveInkClassifier.Luminance(r, g, b);
                    if (x < halfW) { leftLumaSum += lum; leftCount++; }
                    else { rightLumaSum += lum; rightCount++; }
                }
            }

            // Sample harmonious dominant accent color across the whole wallpaper (favoring mid-tone vibrant pixels)
            double accR = 0, accG = 0, accB = 0, accW = 0;
            for (int y = 0; y < totalH; y += 2)
            {
                int rowOff = y * stride;
                for (int x = 0; x < w; x += 2)
                {
                    int idx = rowOff + x * 4;
                    byte b = allPixels[idx];
                    byte g = allPixels[idx + 1];
                    byte r = allPixels[idx + 2];
                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    double sat = maxC > 0 ? (maxC - minC) / (double)maxC : 0;
                    double luma = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                    double weight = 0.15 + sat * sat * 2.5 * (1.0 - Math.Abs(luma - 0.5) * 1.1);
                    if (weight < 0.05) weight = 0.05;
                    accR += r * weight;
                    accG += g * weight;
                    accB += b * weight;
                    accW += weight;
                }
            }

            bool darkInk = count > 0 && LuminanceClassifier.ShouldUseDarkInk(
                (byte)(sumR / count),
                (byte)(sumG / count),
                (byte)(sumB / count));

            lock (Gate)
            {
                if (accW > 0)
                {
                    _cachedAccentColor = Color.FromRgb(
                        (byte)Math.Clamp(Math.Round(accR / accW), 0, 255),
                        (byte)Math.Clamp(Math.Round(accG / accW), 0, 255),
                        (byte)Math.Clamp(Math.Round(accB / accW), 0, 255));
                }
                _cachedPath = path;
                _cachedWriteUtc = writeUtc;
                _cachedDarkInk = darkInk;
                _cachedTopLeftLuma = leftCount > 0 ? (float)(leftLumaSum / leftCount) : (darkInk ? 0.72f : 0.25f);
                _cachedTopRightLuma = rightCount > 0 ? (float)(rightLumaSum / rightCount) : (darkInk ? 0.72f : 0.25f);
                _cachedThumbnailBgra = allPixels;
                _cachedThumbW = w;
                _cachedThumbH = totalH;
            }
            return darkInk;
        }
        catch
        {
            return _cachedDarkInk;
        }
    }

    /// <summary>
    /// Samples REAL-TIME live screen luminance right at the top wallpaper strip behind the transparent Menu Bar
    /// (y = Top + 1..3 — strictly ABOVE all Menu Bar text and strictly ABOVE maximized/AppBar windows!).
    /// Returns (LeftHalfLuma, RightHalfLuma) in [0..1]. Takes &lt; 0.2 ms via a tiny 32x3 GDI DIBSection.
    /// </summary>
    public static bool TrySampleLiveMonitorTopStripLuminance(
        TahoeDesk.Core.Shell.ScreenRect monitorBounds,
        int barHeightPx,
        out float leftLuma,
        out float rightLuma)
    {
        _ = barHeightPx;
        leftLuma = 0.22f;
        rightLuma = 0.22f;
        if (monitorBounds.Width < 32 || monitorBounds.Height < 48) return false;

        const int sampleW = 32;
        const int sampleH = 3;
        // Sample y = Top + 1..3 (pure top-edge wallpaper behind the transparent MenuBar — NEVER hits
        // MenuBar text at y=7..23 and NEVER hits maximized white windows below y=barHeightPx!)
        int srcY = monitorBounds.Top + 1;
        int srcH = Math.Min(3, Math.Max(1, monitorBounds.Bottom - srcY));

        nint screenDc = GetDC(0);
        if (screenDc == 0) return false;

        nint memDc = 0, dib = 0, oldBmp = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return false;

            var bi = new BITMAPINFO
            {
                biSize = Marshal.SizeOf<BITMAPINFO>(),
                biWidth = sampleW,
                biHeight = -sampleH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            dib = CreateDIBSection(screenDc, ref bi, 0, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return false;

            oldBmp = SelectObject(memDc, dib);
            SetStretchBltMode(memDc, 4 /* HALFTONE */);
            if (!StretchBlt(memDc, 0, 0, sampleW, sampleH, screenDc, monitorBounds.Left, srcY, monitorBounds.Width, srcH, 0x00CC0020 /* SRCCOPY */))
            {
                return false;
            }

            byte[] buf = new byte[sampleW * sampleH * 4];
            Marshal.Copy(bits, buf, 0, buf.Length);

            double sumL = 0, sumR = 0;
            int cntL = 0, cntR = 0;
            int half = sampleW / 2;
            for (int y = 0; y < sampleH; y++)
            {
                int row = y * sampleW * 4;
                for (int x = 0; x < sampleW; x++)
                {
                    int idx = row + x * 4;
                    float lum = AdaptiveInkClassifier.Luminance(buf[idx + 2], buf[idx + 1], buf[idx]);
                    if (x < half) { sumL += lum; cntL++; }
                    else { sumR += lum; cntR++; }
                }
            }

            if (cntL > 0) leftLuma = (float)(sumL / cntL);
            if (cntR > 0) rightLuma = (float)(sumR / cntR);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0) SelectObject(memDc, oldBmp);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    /// <summary>
    /// Samples REAL-TIME live screen luminance for a normalized desktop rectangle on the given monitor
    /// (accurate for Glass Desktop Widgets even on Wallpaper Engine / Windows Spotlight!).
    /// </summary>
    public static bool TrySampleLiveMonitorRegionLuminance(
        TahoeDesk.Core.Shell.ScreenRect monitorBounds,
        double leftRatio,
        double topRatio,
        double widthRatio,
        double heightRatio,
        out float luma)
    {
        luma = 0.25f;
        if (monitorBounds.Width < 64 || monitorBounds.Height < 64) return false;

        int srcX = monitorBounds.Left + Math.Clamp((int)Math.Round(leftRatio * monitorBounds.Width), 0, monitorBounds.Width - 8);
        int srcY = monitorBounds.Top + Math.Clamp((int)Math.Round(topRatio * monitorBounds.Height), 0, monitorBounds.Height - 8);
        int srcW = Math.Clamp((int)Math.Round(widthRatio * monitorBounds.Width), 8, monitorBounds.Right - srcX);
        int srcH = Math.Clamp((int)Math.Round(heightRatio * monitorBounds.Height), 8, monitorBounds.Bottom - srcY);

        const int sampleW = 16;
        const int sampleH = 16;
        nint screenDc = GetDC(0);
        if (screenDc == 0) return false;

        nint memDc = 0, dib = 0, oldBmp = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return false;

            var bi = new BITMAPINFO
            {
                biSize = Marshal.SizeOf<BITMAPINFO>(),
                biWidth = sampleW,
                biHeight = -sampleH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            dib = CreateDIBSection(screenDc, ref bi, 0, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return false;

            oldBmp = SelectObject(memDc, dib);
            SetStretchBltMode(memDc, 4 /* HALFTONE */);
            if (!StretchBlt(memDc, 0, 0, sampleW, sampleH, screenDc, srcX, srcY, srcW, srcH, 0x00CC0020 /* SRCCOPY */))
            {
                return false;
            }

            byte[] buf = new byte[sampleW * sampleH * 4];
            Marshal.Copy(bits, buf, 0, buf.Length);

            double sum = 0;
            int total = sampleW * sampleH;
            for (int i = 0; i < total; i++)
            {
                int idx = i * 4;
                sum += AdaptiveInkClassifier.Luminance(buf[idx + 2], buf[idx + 1], buf[idx]);
            }
            luma = (float)(sum / total);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0) SelectObject(memDc, oldBmp);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
        public int bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);
}
