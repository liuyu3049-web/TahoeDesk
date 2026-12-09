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
    private static Color _cachedAccentColor = Color.FromRgb(0x4A, 0x80, 0xD8);
    private static long _lastStatCheckMs;
    private static int _refreshInFlight;

    public static Color GetWallpaperAccentColor()
    {
        TriggerBackgroundRefreshIfStale();
        return _cachedAccentColor;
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
            int count = w * h;
            for (int i = 0; i < count * 4; i += 4)
            {
                sumB += allPixels[i];
                sumG += allPixels[i + 1];
                sumR += allPixels[i + 2];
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
            }
            return darkInk;
        }
        catch
        {
            return _cachedDarkInk;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);
}
