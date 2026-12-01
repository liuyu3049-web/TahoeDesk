using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using TahoeDesk.Core.Config;

namespace TahoeDesk.UI.Widgets;

/// <summary>
/// A single independent desktop widget host window backed by always-on real-time Win11 Acrylic glass
/// (SetWindowCompositionAttribute ACCENT_ENABLE_ACRYLICBLURBEHIND + DWMWCP_ROUND) and pinned at HWND_BOTTOM.
/// Unlike DWMWA_SYSTEMBACKDROP_TYPE (which falls back to opaque flat gray whenever a window is unfocused),
/// ACCENT_ENABLE_ACRYLICBLURBEHIND stays 100% live 60fps translucent glass even while inactive on the desktop!
/// </summary>
internal sealed class WidgetCardWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_BOTTOM = new(1);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_BLURBEHIND = 3;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    private nint _hwnd;
    private bool _isDarkMode;
    private GlassOpacityPreset _preset;
    private bool _isDragging;

    public WidgetCardWindow(double widthDip, double heightDip, UIElement content, bool isDarkMode, GlassOpacityPreset preset)
    {
        _isDarkMode = isDarkMode;
        _preset = preset;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;
        Width = widthDip;
        Height = heightDip;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        // CRITICAL: Over semi-transparent DWM glass surfaces, WPF ClearType falls back to 1-bit aliased jagged text!
        // TextFormattingMode.Ideal + TextRenderingMode.Grayscale produces silky-smooth 256-level antialiasing.
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        Content = content;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != 0)
            {
                nint ex = GetWindowLongPtrW(_hwnd, GWL_EXSTYLE);
                SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
                HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
                ApplyAlwaysOnAcrylic();
                SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        };
    }

    public nint Hwnd => _hwnd;

    public void ApplyTheme(bool isDarkMode, GlassOpacityPreset preset)
    {
        _isDarkMode = isDarkMode;
        _preset = preset;
        ApplyAlwaysOnAcrylic();
    }

    public void SetDragging(bool isDragging)
    {
        if (_isDragging == isDragging) return;
        _isDragging = isDragging;
        ApplyAlwaysOnAcrylic();
    }

    private void ApplyAlwaysOnAcrylic()
    {
        if (_hwnd == 0) return;
        try
        {
            int dark = _isDarkMode ? 1 : 0;
            DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            // Crisp macOS glass rim highlight (COLORREF 0x00BBGGRR)
            int borderColor = _isDarkMode ? 0x00585450 : 0x00F4F2EE;
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));

            // Always-on real-time Acrylic blur with airy macOS Liquid Glass translucency (0xAABBGGRR)
            uint alpha = (_isDarkMode, _preset) switch
            {
                (false, GlassOpacityPreset.Clear) => 0x26u,
                (false, GlassOpacityPreset.Frosted) => 0x62u,
                (false, _) => 0x3Eu,
                (true, GlassOpacityPreset.Clear) => 0x38u,
                (true, GlassOpacityPreset.Frosted) => 0x72u,
                (true, _) => 0x50u
            };
            uint bgr = _isDarkMode ? 0x00241A16u : 0x00FFFCFAu; // dark slate vs airy cool-white
            uint gradientColor = (alpha << 24) | bgr;

            var accent = new ACCENT_POLICY
            {
                // Temporarily use lightweight DWM blur-behind during live drag for 120Hz zero-stutter motion,
                // then restore rich Gaussian Acrylic immediately upon mouse release.
                AccentState = _isDragging ? ACCENT_ENABLE_BLURBEHIND : ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2, // Use GradientColor tint alpha
                GradientColor = gradientColor,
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
                SetWindowCompositionAttribute(_hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && lParam != 0)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.hwndInsertAfter = HWND_BOTTOM;
            Marshal.StructureToPtr(wp, lParam, false);
        }
        return 0;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
