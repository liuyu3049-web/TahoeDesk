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
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Official Windows 11 22H2/23H2/24H2 real-time Acrylic frosted glass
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

    private static double _unifiedCardOpacity = 0.88;
    private static LinearGradientBrush _unifiedLightShellBg = BuildShellGradient(0.88, isDark: false);
    private static LinearGradientBrush _unifiedDarkShellBg = BuildShellGradient(0.88, isDark: true);
    private static readonly SolidColorBrush UnifiedLightShellBorder = CreateFrozenBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush UnifiedDarkShellBorder = CreateFrozenBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

    private static LinearGradientBrush BuildShellGradient(double opacity, bool isDark)
    {
        double clamped = Math.Clamp(opacity, 0.45, 1.0);
        byte topA = (byte)Math.Round(Math.Clamp(isDark ? clamped - 0.02 : clamped + 0.04, 0.40, 1.0) * 255.0);
        byte botA = (byte)Math.Round(Math.Clamp(isDark ? clamped - 0.06 : clamped - 0.02, 0.36, 0.98) * 255.0);
        Color top = isDark ? Color.FromArgb(topA, 0x20, 0x23, 0x2E) : Color.FromArgb(topA, 0xF6, 0xF8, 0xFC);
        Color bottom = isDark ? Color.FromArgb(botA, 0x16, 0x18, 0x22) : Color.FromArgb(botA, 0xE9, 0xEE, 0xF7);
        var g = new LinearGradientBrush(top, bottom, 90);
        g.Freeze();
        return g;
    }

    public static void SetUnifiedShellCardOpacity(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.45, 1.0);
        if (Math.Abs(clamped - _unifiedCardOpacity) < 0.004) return;
        _unifiedCardOpacity = clamped;
        _unifiedLightShellBg = BuildShellGradient(clamped, isDark: false);
        _unifiedDarkShellBg = BuildShellGradient(clamped, isDark: true);
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// Applies the unified Notification-Center-style soft translucent frosted card shell
    /// (crisp ClearType text, configurable translucency, subtle 1px border, zero DXGI/DWM artifacts).
    /// </summary>
    public static void ApplyUnifiedShellCard(System.Windows.Controls.Border shellBorder, bool isDarkMode)
    {
        shellBorder.Background = isDarkMode ? _unifiedDarkShellBg : _unifiedLightShellBg;
        shellBorder.BorderBrush = isDarkMode ? UnifiedDarkShellBorder : UnifiedLightShellBorder;
    }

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
    /// Applies native Windows 11 rounded corners, dark/light chrome hint, and subtle 1px border
    /// WITHOUT DwmExtendFrameIntoClientArea(-1) or ACCENT_ENABLE_ACRYLICBLURBEHIND — ideal for
    /// AllowsTransparency="False" windows hosting native Win32 HwndHost controls (e.g. QuickLook IPreviewHandler)
    /// so WPF DX9 never blanks out on any GPU driver while Win32 child windows remain 100% visible.
    /// </summary>
    public static void ApplyRoundedNativeFrame(nint hwnd, bool isDarkMode)
    {
        if (hwnd == 0) return;
        try
        {
            int dark = isDarkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int borderColor = isDarkMode ? 0x004E525E : 0x00D0D6E0;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// True real-time 120fps Windows 11 Acrylic frosted glass stack for borderless WPF windows
    /// (WindowStyle="None", AllowsTransparency="False", Background="Transparent"):
    /// - Transparent WPF CompositionTarget + full-client DwmExtendFrameIntoClientArea(-1)
    /// - Native Win11 rounded corners (DWMWCP_ROUND) + subtle 1px native DWM border + native drop shadow
    /// - SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND): stays 100% transparent blurred glass
    ///   even when unfocused, topmost, or during screenshots (never turns opaque gray like DWMSBT_TRANSIENTWINDOW
    ///   and never renders a duplicate Win32 close button!).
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

            // 1. Force WPF HwndTarget composition surface transparent so DWM Acrylic blur shines 100% through
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
            {
                target.BackgroundColor = Colors.Transparent;
            }

            // 2. Extend DWM glass frame across the entire client area (enables native shadow + per-pixel alpha composite)
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            // 3. Apply native Win11 dark/light mode, rounded corners, and crisp 1px glass border
            int dark = effectiveDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int borderColor = effectiveDark ? 0x004E525E : 0x00DCE2EC;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

            // 4. Real-time 120fps DWM Acrylic blur with calibrated translucency scaled by WindowOpacity slider
            double sliderScale = Math.Clamp((_unifiedCardOpacity - 0.35) / 0.65, 0.25, 1.15);
            double baseAlpha = preset switch
            {
                TahoeDesk.Core.Config.GlassOpacityPreset.Clear => effectiveDark ? 0.36 : 0.32,
                TahoeDesk.Core.Config.GlassOpacityPreset.Balanced => effectiveDark ? 0.50 : 0.46,
                _ => effectiveDark ? 0.66 : 0.62
            };
            byte a = (byte)Math.Clamp(Math.Round(baseAlpha * sliderScale * 255.0), 22, 212);
            byte r = effectiveDark ? (byte)0x18 : (byte)0xF6;
            byte g = effectiveDark ? (byte)0x1A : (byte)0xF8;
            byte b = effectiveDark ? (byte)0x22 : (byte)0xFC;

            if (tintStyle == TahoeDesk.Core.Config.GlassTintStyle.Tinted)
            {
                var ac = WallpaperLuminanceSampler.GetWallpaperAccentColor();
                r = (byte)Math.Clamp(Math.Round(r * 0.84 + ac.R * 0.16), 0, 255);
                g = (byte)Math.Clamp(Math.Round(g * 0.84 + ac.G * 0.16), 0, 255);
                b = (byte)Math.Clamp(Math.Round(b * 0.84 + ac.B * 0.16), 0, 255);
            }

            uint abgr = ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
            var policy = new AccentPolicy
            {
                AccentState = 4 /* ACCENT_ENABLE_ACRYLICBLURBEHIND */,
                AccentFlags = 2,
                GradientColor = abgr,
                AnimationId = 0
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = 19 /* WCA_ACCENT_POLICY */,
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

    /// <summary>
    /// Hit-testable ultra-transparent overlay brush layered over DWM Acrylic so clicks/DragMove hit everywhere
    /// without clouding the live 120fps frosted glass blur underneath.
    /// </summary>
    public static SolidColorBrush BuildAcrylicTintBrush(
        bool isDarkMode,
        TahoeDesk.Core.Config.GlassOpacityPreset preset,
        TahoeDesk.Core.Config.GlassTintStyle tintStyle)
    {
        _ = isDarkMode;
        _ = preset;
        _ = tintStyle;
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>
    /// Applies or disables Windows Acrylic blur via SetWindowCompositionAttribute (zero DXGI overhead).
    /// Matches Atrium Desktop's MenuBarStyle Light (0x80F0F0F0) / Dark (0x70201E1E) / Transparent (disabled).
    /// </summary>
    public static void ApplyClassicAcrylicBackdrop(nint hwnd, bool enabled, bool isDarkMode)
    {
        if (hwnd == 0) return;
        try
        {
            var policy = new AccentPolicy
            {
                AccentState = enabled ? 4 /* ACCENT_ENABLE_ACRYLICBLURBEHIND */ : 0 /* ACCENT_DISABLED */,
                AccentFlags = 2,
                GradientColor = enabled ? (isDarkMode ? 0x70201E1Eu : 0x80F0F0F0u) : 0u,
                AnimationId = 0
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = 19 /* WCA_ACCENT_POLICY */,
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

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS pMarInset);
}
