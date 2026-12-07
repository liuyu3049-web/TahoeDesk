using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace TahoeDesk.UI.Glass;

public static class WindowInteropHelperEx
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TRANSPARENT = 0x00000020;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Real-time Win11 Acrylic frosted glass
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private static readonly nint HWND_TOPMOST = new(-1);

    public static void ApplyShellOverlayStyles(nint hwnd)
    {
        if (hwnd == 0) return;

        nint style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        style |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, style);
    }

    public static void MakeClickThrough(nint hwnd)
    {
        if (hwnd == 0) return;
        nint style = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        style |= WS_EX_TRANSPARENT;
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, style);
    }

    /// <summary>
    /// Applies real-time Windows 11 DWM Acrylic frosted translucent glass with crisp native rounded corners
    /// and shadow — eliminates stale DXGI frames, self-capture ghosts, and uneven opacity over arbitrary windows.
    /// </summary>
    public static void ApplyNativeAcrylicGlass(nint hwnd, bool isDarkMode)
    {
        if (hwnd == 0) return;
        try
        {
            int dark = isDarkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int backdrop = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            int borderColor = isDarkMode ? 0x004A4644 : 0x00D8D4D0;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// Builds a uniform translucent tint overlay brush layered cleanly over real-time DWM Acrylic glass,
    /// respecting OpacityPreset (Clear/Balanced/Frosted) and GlassTintStyle (Clear/Tinted/Dark).
    /// </summary>
    public static SolidColorBrush BuildAcrylicTintBrush(
        bool isDarkMode,
        TahoeDesk.Core.Config.GlassOpacityPreset preset,
        TahoeDesk.Core.Config.GlassTintStyle tintStyle)
    {
        bool effectiveDark = tintStyle == TahoeDesk.Core.Config.GlassTintStyle.Dark || isDarkMode;
        byte alpha = preset switch
        {
            TahoeDesk.Core.Config.GlassOpacityPreset.Clear => effectiveDark ? (byte)0x3E : (byte)0x48,
            TahoeDesk.Core.Config.GlassOpacityPreset.Balanced => effectiveDark ? (byte)0x5C : (byte)0x68,
            _ => effectiveDark ? (byte)0x7E : (byte)0x8A
        };

        Color baseCol = effectiveDark
            ? Color.FromRgb(0x16, 0x18, 0x20)
            : Color.FromRgb(0xF6, 0xF8, 0xFC);

        if (tintStyle == TahoeDesk.Core.Config.GlassTintStyle.Tinted)
        {
            var ac = WallpaperLuminanceSampler.GetWallpaperAccentColor();
            byte r = (byte)Math.Clamp(Math.Round(baseCol.R * 0.72 + ac.R * 0.28), 0, 255);
            byte g = (byte)Math.Clamp(Math.Round(baseCol.G * 0.72 + ac.G * 0.28), 0, 255);
            byte b = (byte)Math.Clamp(Math.Round(baseCol.B * 0.72 + ac.B * 0.28), 0, 255);
            baseCol = Color.FromRgb(r, g, b);
        }

        var brush = new SolidColorBrush(Color.FromArgb(alpha, baseCol.R, baseCol.G, baseCol.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// Re-asserts HWND_TOPMOST without stealing focus or triggering layout.
    /// Prevents apps like WPS Office / Electron / Qt from slipping above the Dock or MenuBar in Z-order.
    /// </summary>
    public static void EnsureTopmost(nint hwnd)
    {
        if (hwnd == 0) return;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    // Intentionally kept as a no-op: WDA_EXCLUDEFROMCAPTURE hides TahoeDesk's MenuBar/Dock/Popups
    // from Windows Snipping Tool, WeChat/Snipaste screenshots, and remote desktop apps (ToDesk/Sunlogin/RustDesk/RDP).
    // Self-capture glass feedback is prevented directly in LiquidGlass.hlsl (adjacent reflection / frozen pre-popup frame).
    public static void ExcludeFromCapture(nint hwnd)
    {
    }

    public static void ExcludeVisualFromCapture(Visual? visual)
    {
    }

    public static bool IsSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val == 0;
            }
        }
        catch { }

        return true;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
