using System;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Shell;

public enum WindowTilePreset
{
    LeftHalf,
    RightHalf,
    Maximize,
    Center,
    LeftThird,
    CenterThird,
    RightThird
}

/// <summary>
/// macOS Sequoia / Magnet-style zero-injection window tiler using standard Win32 SetWindowPos
/// with DWM invisible-border compensation so windows align cleanly within monitor work area.
/// </summary>
public static class WindowTilingService
{
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    public static ScreenRect ComputeTargetRect(ScreenRect workArea, WindowTilePreset preset, int gapPx = 8)
    {
        int g = Math.Max(0, gapPx);
        int x = workArea.Left + g;
        int y = workArea.Top + g;
        int w = Math.Max(320, workArea.Width - g * 2);
        int h = Math.Max(240, workArea.Height - g * 2);

        return preset switch
        {
            WindowTilePreset.LeftHalf => new ScreenRect(x, y, x + (w - g) / 2, y + h),
            WindowTilePreset.RightHalf => new ScreenRect(x + (w + g) / 2, y, x + w, y + h),
            WindowTilePreset.Maximize => new ScreenRect(x, y, x + w, y + h),
            WindowTilePreset.Center => ComputeCentered(x, y, w, h, 0.74, 0.84),
            WindowTilePreset.LeftThird => new ScreenRect(x, y, x + (w - g * 2) / 3, y + h),
            WindowTilePreset.CenterThird => new ScreenRect(x + (w - g * 2) / 3 + g, y, x + ((w - g * 2) * 2) / 3 + g, y + h),
            WindowTilePreset.RightThird => new ScreenRect(x + ((w - g * 2) * 2) / 3 + g * 2, y, x + w, y + h),
            _ => new ScreenRect(x, y, x + w, y + h)
        };
    }

    private static ScreenRect ComputeCentered(int x, int y, int w, int h, double wRatio, double hRatio)
    {
        int cw = Math.Max(420, (int)Math.Round(w * wRatio));
        int ch = Math.Max(320, (int)Math.Round(h * hRatio));
        int cx = x + (w - cw) / 2;
        int cy = y + (h - ch) / 2;
        return new ScreenRect(cx, cy, cx + cw, cy + ch);
    }

    public static ScreenRect? ApplyTile(
        nint hwnd,
        MonitorContext monitor,
        WindowTilePreset preset,
        int topClearancePx = 0,
        int bottomClearancePx = 0)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd)) return null;

        var bounds = monitor.Bounds;
        var wa = monitor.WorkArea.Width > 0 ? monitor.WorkArea : bounds;
        int safeTop = Math.Max(wa.Top, bounds.Top + Math.Max(0, topClearancePx));
        int safeBottom = Math.Min(wa.Bottom, bounds.Bottom - Math.Max(0, bottomClearancePx));
        var usable = new ScreenRect(wa.Left, safeTop, wa.Right, Math.Max(safeTop + 260, safeBottom));
        // Flush 0px alignment with top MenuBar, screen edges, and bottom Dock (just like native Win+Arrow, minus Dock overlap!)
        var target = ComputeTargetRect(usable, preset, gapPx: 0);

        if (IsZoomed(hwnd) || IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        // Compensate for Windows 11 invisible DWM resize borders (~7px left/right/bottom), matching DockSafeZoomManager 1:1
        int padL = 0, padT = 0, padR = 0, padB = 0;
        if (GetWindowRect(hwnd, out var winR) && DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var extR, Marshal.SizeOf<RECT>()) == 0)
        {
            padL = Math.Clamp(extR.Left - winR.Left, 0, 24);
            padT = Math.Clamp(extR.Top - winR.Top, 0, 24);
            padR = Math.Clamp(winR.Right - extR.Right, 0, 24);
            padB = Math.Clamp(winR.Bottom - extR.Bottom, 0, 24);
        }

        int finalX = target.Left - padL;
        int finalY = target.Top - padT;
        int finalW = Math.Max(260, target.Width + padL + padR);
        int finalH = Math.Max(200, target.Height + padT + padB);

        SetWindowPos(hwnd, 0, finalX, finalY, finalW, finalH, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        // Always enforce crisp Windows 11 rounded corners on tiled windows (eliminates square corners after Aero Snap/Maximize!)
        int roundPref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref roundPref, sizeof(int));
        return target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
