using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TahoeDesk.UI.Dock;

/// <summary>
/// Captures a lightweight static window snapshot right before minimization (EVENT_SYSTEM_MINIMIZESTART)
/// using Win32 PrintWindow(PW_RENDERFULLCONTENT) with clean GDI resource disposal.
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
                    return (fallbackMonitorWidthDip, Math.Max(300, fallbackMonitorHeightDip - 110));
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
            int w = extRc.Right - extRc.Left;
            int h = extRc.Bottom - extRc.Top;
            if (w >= 120 && h >= 100 && w <= 10000 && h <= 10000)
            {
                return (w / scale, h / scale);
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
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return null;
        if (!GetWindowRect(hwnd, out RECT rc)) return null;

        int srcW = rc.Right - rc.Left;
        int srcH = rc.Bottom - rc.Top;
        if (srcW < 64 || srcH < 48 || srcW > 8192 || srcH > 8192) return null;

        // Crop invisible Win11 resize borders when DWM extended frame bounds are available
        int cropX = 0, cropY = 0, cropW = srcW, cropH = srcH;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT extRc, Marshal.SizeOf<RECT>()) == 0)
        {
            int ex = Math.Clamp(extRc.Left - rc.Left, 0, srcW - 32);
            int ey = Math.Clamp(extRc.Top - rc.Top, 0, srcH - 32);
            int ew = Math.Clamp(extRc.Right - extRc.Left, 32, srcW - ex);
            int eh = Math.Clamp(extRc.Bottom - extRc.Top, 32, srcH - ey);
            if (ew >= 64 && eh >= 48)
            {
                cropX = ex;
                cropY = ey;
                cropW = ew;
                cropH = eh;
            }
        }

        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;

        nint fullDc = 0, fullBmp = 0, oldFull = 0;
        nint thumbDc = 0, thumbBmp = 0, oldThumb = 0;

        try
        {
            fullDc = CreateCompatibleDC(screenDc);
            fullBmp = CreateCompatibleBitmap(screenDc, srcW, srcH);
            if (fullDc == 0 || fullBmp == 0) return null;
            oldFull = SelectObject(fullDc, fullBmp);

            if (!PrintWindow(hwnd, fullDc, PW_RENDERFULLCONTENT))
            {
                return null;
            }

            // Preserve exact visual aspect ratio inside targetWidth x targetHeight
            double scale = Math.Min((double)targetWidth / cropW, (double)targetHeight / cropH);
            if (scale > 1.0) scale = 1.0;
            int dstW = Math.Max(32, (int)Math.Round(cropW * scale));
            int dstH = Math.Max(24, (int)Math.Round(cropH * scale));

            thumbDc = CreateCompatibleDC(screenDc);
            thumbBmp = CreateCompatibleBitmap(screenDc, dstW, dstH);
            if (thumbDc == 0 || thumbBmp == 0) return null;
            oldThumb = SelectObject(thumbDc, thumbBmp);

            SetStretchBltMode(thumbDc, HALFTONE);
            StretchBlt(thumbDc, 0, 0, dstW, dstH, fullDc, cropX, cropY, cropW, cropH, SRCCOPY);

            var rawBmp = Imaging.CreateBitmapSourceFromHBitmap(
                thumbBmp,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            var opaqueBmp = new FormatConvertedBitmap(rawBmp, PixelFormats.Bgr32, null, 0);
            opaqueBmp.Freeze();
            return opaqueBmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (oldThumb != 0 && thumbDc != 0) SelectObject(thumbDc, oldThumb);
            if (thumbBmp != 0) DeleteObject(thumbBmp);
            if (thumbDc != 0) DeleteDC(thumbDc);

            if (oldFull != 0 && fullDc != 0) SelectObject(fullDc, oldFull);
            if (fullBmp != 0) DeleteObject(fullBmp);
            if (fullDc != 0) DeleteDC(fullDc);

            ReleaseDC(0, screenDc);
        }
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
    private static extern bool IsIconic(nint hWnd);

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
    private static extern nint CreateCompatibleBitmap(nint hdc, int nWidth, int nHeight);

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
}
