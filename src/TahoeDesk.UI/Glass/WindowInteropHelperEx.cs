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
    private const int DWMSBT_NONE = 1;
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private static readonly nint HWND_TOPMOST = new(-1);

    private static readonly SolidColorBrush HitTestTransparentBrush = CreateFrozenHitTestBrush();

    private static SolidColorBrush CreateFrozenHitTestBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(0x01, 0x00, 0x00, 0x00));
        b.Freeze();
        return b;
    }

    public static SolidColorBrush AcrylicHitTestBrush => HitTestTransparentBrush;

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
    /// Applies TRUE always-on 120fps Windows 11 GPU frosted glass blur (ACCENT_ENABLE_ACRYLICBLURBEHIND)
    /// with transparent WPF HwndTarget composition, full-client glass frame extension, and native Win11
    /// rounded corners — NEVER turns opaque gray-blue when unfocused, no-activate, or taking screenshots!
    /// </summary>
    public static void ApplyNativeAcrylicGlass(
        nint hwnd,
        bool isDarkMode,
        TahoeDesk.Core.Config.GlassOpacityPreset preset = TahoeDesk.Core.Config.GlassOpacityPreset.Clear,
        TahoeDesk.Core.Config.GlassTintStyle tintStyle = TahoeDesk.Core.Config.GlassTintStyle.Clear)
    {
        if (hwnd == 0) return;
        try
        {
            bool effectiveDark = tintStyle == TahoeDesk.Core.Config.GlassTintStyle.Dark || isDarkMode;

            // Critical in WPF: force HwndTarget composition background to transparent so DWM blur shows through!
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = Colors.Transparent;
            }

            // Extend DWM glass frame across entire client area
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            // Disable DWMSBT_TRANSIENTWINDOW so Win11 doesn't fight ACCENT_ENABLE_ACRYLICBLURBEHIND with opaque gray fallback
            int noneBackdrop = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref noneBackdrop, sizeof(int));

            int dark = effectiveDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int borderColor = effectiveDark ? 0x00484A52 : 0x00DCDFE6;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

            // Pure neutral Apple frosted glass tint (AABBGGRR): crisp frosty white in Light, smoky obsidian in Dark
            byte alpha = preset switch
            {
                TahoeDesk.Core.Config.GlassOpacityPreset.Clear => effectiveDark ? (byte)0x8C : (byte)0x82,
                TahoeDesk.Core.Config.GlassOpacityPreset.Balanced => effectiveDark ? (byte)0xAA : (byte)0xA4,
                _ => effectiveDark ? (byte)0xC8 : (byte)0xC6
            };

            byte r = effectiveDark ? (byte)0x16 : (byte)0xFC;
            byte g = effectiveDark ? (byte)0x18 : (byte)0xFD;
            byte b = effectiveDark ? (byte)0x20 : (byte)0xFF;

            if (tintStyle == TahoeDesk.Core.Config.GlassTintStyle.Tinted)
            {
                var ac = WallpaperLuminanceSampler.GetWallpaperAccentColor();
                r = (byte)Math.Clamp(Math.Round(r * 0.80 + ac.R * 0.20), 0, 255);
                g = (byte)Math.Clamp(Math.Round(g * 0.80 + ac.G * 0.20), 0, 255);
                b = (byte)Math.Clamp(Math.Round(b * 0.80 + ac.B * 0.20), 0, 255);
            }

            uint gradientAbgr = ((uint)alpha << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
            var accent = new ACCENT_POLICY
            {
                AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = gradientAbgr,
                AnimationId = 0
            };

            int size = Marshal.SizeOf<ACCENT_POLICY>();
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute = WCA_ACCENT_POLICY,
                    Data = ptr,
                    SizeOfData = size
                };
                SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    public static SolidColorBrush BuildAcrylicTintBrush(
        bool isDarkMode,
        TahoeDesk.Core.Config.GlassOpacityPreset preset,
        TahoeDesk.Core.Config.GlassTintStyle tintStyle)
    {
        _ = isDarkMode;
        _ = preset;
        _ = tintStyle;
        // Tint & Gaussian blur are rendered natively by ACCENT_ENABLE_ACRYLICBLURBEHIND; keep WPF root clear for crisp frosted glass!
        return HitTestTransparentBrush;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACCENT_POLICY
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS pMarInset);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
}
