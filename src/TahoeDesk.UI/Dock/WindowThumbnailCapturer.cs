using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TahoeDesk.UI.Dock;

/// <summary>
/// Captures a crisp static window snapshot using Win32 PrintWindow(PW_RENDERFULLCONTENT)
/// with Atrium-style blank-frame detection (32+ differing pixels) and automatic fallback to
/// PrintWindow(0) / live screen BitBlt so Electron, WeChat, QQ, WPS, and Explorer windows
/// never produce blank white cards!
/// </summary>
public static class WindowThumbnailCapturer
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int SW_SHOWMAXIMIZED = 3;
    private const uint WPF_RESTORETOMAXIMIZED = 0x0002;
    private const int HALFTONE = 4;
    private const int SRCCOPY = 0x00CC0020;

    /// <summary>
    /// Queries a window's true visual dimensions in DIPs even if currently minimized.
    /// Uses DWMWA_EXTENDED_FRAME_BOUNDS when visible, or GetWindowPlacement.rcNormalPosition when minimized.
    /// </summary>
    public static (double WidthDip, double HeightDip) GetVisualWindowSizeDip(
        nint hwnd,
        double dpiScale,
        double fallbackMonitorWidthDip,
        double fallbackMonitorHeightDip)
    {
        double scale = dpiScale > 0.25 ? dpiScale : 1.0;
        if (hwnd == 0 || !IsWindow(hwnd))
        {
            return (fallbackMonitorWidthDip * 0.62, fallbackMonitorHeightDip * 0.62);
        }

        if (IsIconic(hwnd))
        {
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (GetWindowPlacement(hwnd, ref wp))
            {
                if ((wp.flags & WPF_RESTORETOMAXIMIZED) != 0 || wp.showCmd == SW_SHOWMAXIMIZED)
                {
                    return (fallbackMonitorWidthDip, fallbackMonitorHeightDip);
                }

                int nw = wp.rcNormalPosition.Right - wp.rcNormalPosition.Left;
                int nh = wp.rcNormalPosition.Bottom - wp.rcNormalPosition.Top;
                if (nw >= 120 && nh >= 100 && nw <= 10000 && nh <= 10000)
                {
                    return (nw / scale, nh / scale);
                }
            }

            return (fallbackMonitorWidthDip * 0.62, fallbackMonitorHeightDip * 0.62);
        }

        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT extRc, Marshal.SizeOf<RECT>()) == 0)
        {
            int ew = extRc.Right - extRc.Left;
            int eh = extRc.Bottom - extRc.Top;
            if (ew >= 120 && eh >= 100 && ew <= 10000 && eh <= 10000)
            {
                return (ew / scale, eh / scale);
            }
        }

        if (GetWindowRect(hwnd, out RECT rc))
        {
            int w = rc.Right - rc.Left;
            int h = rc.Bottom - rc.Top;
            if (w >= 120 && h >= 100 && w <= 10000 && h <= 10000)
            {
                return (w / scale, h / scale);
            }
        }

        return (fallbackMonitorWidthDip * 0.62, fallbackMonitorHeightDip * 0.62);
    }

    public static BitmapSource? CaptureThumbnail(nint hwnd, int targetWidth = 360, int targetHeight = 360)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd) || !IsWindowVisible(hwnd) || IsHungAppWindow(hwnd))
        {
            return null;
        }
        if (!GetWindowRect(hwnd, out RECT rc)) return null;

        int srcW = rc.Right - rc.Left;
        int srcH = rc.Bottom - rc.Top;
        if (srcW < 64 || srcH < 48 || srcW > 8192 || srcH > 8192) return null;

        // Crop invisible Win11 resize borders when DWM extended frame bounds are available
        int cropX = 0, cropY = 0, cropW = srcW, cropH = srcH;
        RECT extRc = rc;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRc, Marshal.SizeOf<RECT>()) == 0)
        {
            int ex = Math.Clamp(dwmRc.Left - rc.Left, 0, srcW - 32);
            int ey = Math.Clamp(dwmRc.Top - rc.Top, 0, srcH - 32);
            int ew = Math.Clamp(dwmRc.Right - dwmRc.Left, 32, srcW - ex);
            int eh = Math.Clamp(dwmRc.Bottom - dwmRc.Top, 32, srcH - ey);
            if (ew >= 64 && eh >= 48)
            {
                cropX = ex;
                cropY = ey;
                cropW = ew;
                cropH = eh;
                extRc = dwmRc;
            }
        }

        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;

        nint fullDc = 0, fullDib = 0, oldFull = 0;
        nint thumbDc = 0, thumbDib = 0, oldThumb = 0;

        try
        {
            // Preserve exact visual aspect ratio inside targetWidth x targetHeight
            double scale = Math.Min((double)targetWidth / cropW, (double)targetHeight / cropH);
            if (scale > 1.0) scale = 1.0;
            int dstW = Math.Max(32, (int)Math.Round(cropW * scale));
            int dstH = Math.Max(24, (int)Math.Round(cropH * scale));

            fullDc = CreateCompatibleDC(screenDc);
            var fullBi = CreateTopDownBgra32Info(srcW, srcH);
            fullDib = CreateDIBSection(screenDc, ref fullBi, 0, out nint fullBits, 0, 0);
            if (fullDc == 0 || fullDib == 0 || fullBits == 0) return null;
            oldFull = SelectObject(fullDc, fullDib);

            thumbDc = CreateCompatibleDC(screenDc);
            var thumbBi = CreateTopDownBgra32Info(dstW, dstH);
            thumbDib = CreateDIBSection(screenDc, ref thumbBi, 0, out nint thumbBits, 0, 0);
            if (thumbDc == 0 || thumbDib == 0 || thumbBits == 0) return null;
            oldThumb = SelectObject(thumbDc, thumbDib);
            SetStretchBltMode(thumbDc, HALFTONE);

            bool captured = false;

            // Attempt 1: PrintWindow with PW_RENDERFULLCONTENT (GPU/DWM composited content)
            if (PrintWindow(hwnd, fullDc, PW_RENDERFULLCONTENT))
            {
                GdiFlush();
                StretchBlt(thumbDc, 0, 0, dstW, dstH, fullDc, cropX, cropY, cropW, cropH, SRCCOPY);
                GdiFlush();
                captured = IsCompleteCaptureBgra(thumbBits, dstW, dstH);
            }

            // Attempt 2: Live screen BitBlt fallback when window is currently the foreground window
            // (captures 100% of GPU/Electron/CEF/Qt DirectComposition content when PrintWindow clips the lower half!)
            if (!captured && GetForegroundWindow() == hwnd)
            {
                if (StretchBlt(thumbDc, 0, 0, dstW, dstH, screenDc, extRc.Left, extRc.Top, cropW, cropH, SRCCOPY))
                {
                    GdiFlush();
                    captured = IsCompleteCaptureBgra(thumbBits, dstW, dstH);
                }
            }

            // Attempt 3: Classic PrintWindow(0) for GDI / legacy Win32 apps where PW_RENDERFULLCONTENT returns blank
            if (!captured && PrintWindow(hwnd, fullDc, 0))
            {
                GdiFlush();
                StretchBlt(thumbDc, 0, 0, dstW, dstH, fullDc, cropX, cropY, cropW, cropH, SRCCOPY);
                GdiFlush();
                captured = IsCompleteCaptureBgra(thumbBits, dstW, dstH);
            }

            if (!captured)
            {
                return null;
            }

            int stride = dstW * 4;
            byte[] pixels = new byte[stride * dstH];
            Marshal.Copy(thumbBits, pixels, 0, pixels.Length);
            // Force opaque alpha channel (PrintWindow leaves alpha=0 on many Win32/Electron windows!)
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }

            var bmp = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldThumb != 0 && thumbDc != 0) SelectObject(thumbDc, oldThumb);
            if (thumbDib != 0) DeleteObject(thumbDib);
            if (thumbDc != 0) DeleteDC(thumbDc);

            if (oldFull != 0 && fullDc != 0) SelectObject(fullDc, oldFull);
            if (fullDib != 0) DeleteObject(fullDib);
            if (fullDc != 0) DeleteDC(fullDc);

            ReleaseDC(0, screenDc);
        }
    }

    /// <summary>
    /// Atrium Desktop's blank-frame detector (window_snapshot.cpp:Blank):
    /// rejects all-zero, all-white, or near-uniform unrendered surfaces; requires 32+ pixels differing from center.
    /// </summary>
    private static unsafe bool IsBlankBgra(nint bits, int w, int h)
    {
        if (bits == 0 || w < 8 || h < 8) return true;
        byte* src = (byte*)bits;
        int stride = w * 4;
        byte* mid = src + (h / 2) * stride + (w / 2) * 4;
        byte mb = mid[0], mg = mid[1], mr = mid[2];
        bool nonZero = (mb | mg | mr) != 0;
        int diff = 0;

        for (int y = 0; y < h; y += 3)
        {
            byte* row = src + y * stride;
            for (int x = 0; x < w; x += 3)
            {
                byte* p = row + x * 4;
                byte b = p[0], g = p[1], r = p[2];
                if (!nonZero && (b | g | r) != 0) nonZero = true;
                if (Math.Abs(b - mb) > 6 || Math.Abs(g - mg) > 6 || Math.Abs(r - mr) > 6)
                {
                    if (++diff >= 32) return false;
                }
            }
        }
        return !nonZero || diff < 32;
    }

    private static unsafe bool IsCompleteCaptureBgra(nint bits, int w, int h)
    {
        if (IsBlankBgra(bits, w, h)) return false;
        return !HasSolidBlankLowerBandBgra(bits, w, h);
    }

    /// <summary>
    /// Rejects Chromium/Electron/CEF/Qt PrintWindow partial-composition frames where the lower 35% of the
    /// window is completely unrendered pure solid white (255,255,255) or pure solid black (0,0,0) across
    /// the full width including sidebars and borders.
    /// </summary>
    private static unsafe bool HasSolidBlankLowerBandBgra(nint bits, int w, int h)
    {
        if (bits == 0 || w < 24 || h < 24) return false;
        byte* src = (byte*)bits;
        int stride = w * 4;
        int yStart = (int)(h * 0.65);
        int total = 0;
        int pureWhite = 0;
        int pureBlack = 0;

        for (int y = yStart; y < h; y += 2)
        {
            byte* row = src + y * stride;
            for (int x = 2; x < w - 2; x += 2)
            {
                byte* p = row + x * 4;
                byte b = p[0], g = p[1], r = p[2];
                total++;
                if (r >= 252 && g >= 252 && b >= 252) pureWhite++;
                else if (r <= 3 && g <= 3 && b <= 3) pureBlack++;
            }
        }

        if (total < 32) return false;
        return pureWhite >= total * 0.992 || pureBlack >= total * 0.992;
    }

    private static BITMAPINFO CreateTopDownBgra32Info(int width, int height) => new()
    {
        biSize = Marshal.SizeOf<BITMAPINFO>(),
        biWidth = width,
        biHeight = -height,
        biPlanes = 1,
        biBitCount = 32,
        biCompression = 0
    };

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

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public uint flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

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

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();
}
