using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.UI.Notifications;

/// <summary>
/// macOS-style real Win11 Acrylic frosted 16-segment Volume / Mute HUD overlay.
/// Click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW), razor-sharp vector icon, zero polling.
/// </summary>
public partial class VolumeHudWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const nint WS_EX_TRANSPARENT = 0x00000020;

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic real blur!

    private readonly Border[] _segments = new Border[16];
    private readonly DispatcherTimer _hideTimer;
    private bool _isDarkMode = true;
    private nint _selfHwnd;

    public VolumeHudWindow()
    {
        InitializeComponent();

        for (int i = 0; i < _segments.Length; i++)
        {
            var seg = new Border
            {
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(1, 0, 1, 0)
            };
            _segments[i] = seg;
            SegmentsGrid.Children.Add(seg);
        }

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1250) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            if (_selfHwnd != 0)
            {
                nint ex = GetWindowLongPtrW(_selfHwnd, GWL_EXSTYLE);
                SetWindowLongPtrW(_selfHwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT);
                ApplyDwmAcrylic(_isDarkMode);
            }
        };
    }

    public void ShowVolume(MonitorContext monitor, int percent, bool isMuted, bool isDarkMode)
    {
        _isDarkMode = isDarkMode;
        ApplyTheme(isDarkMode);

        int clamped = Math.Clamp(percent, 0, 100);
        bool silent = isMuted || clamped == 0;
        Wave1Path.Visibility = !silent && clamped >= 1 ? Visibility.Visible : Visibility.Collapsed;
        Wave2Path.Visibility = !silent && clamped >= 34 ? Visibility.Visible : Visibility.Collapsed;
        Wave3Path.Visibility = !silent && clamped >= 67 ? Visibility.Visible : Visibility.Collapsed;
        MuteSlashPath.Visibility = silent ? Visibility.Visible : Visibility.Collapsed;

        VolumeLabel.Text = isMuted ? "静音" : $"{clamped}%";

        int litCount = isMuted ? 0 : (int)Math.Round(clamped / 100.0 * _segments.Length);
        var litBrush = Freeze(isDarkMode ? Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xEC, 0x16, 0x18, 0x20));
        var dimBrush = Freeze(isDarkMode ? Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x2A, 0x00, 0x00, 0x00));

        for (int i = 0; i < _segments.Length; i++)
        {
            _segments[i].Background = i < litCount ? litBrush : dimBrush;
        }

        double monLeft = monitor.Bounds.Left / monitor.DpiScale;
        double monWidth = monitor.Bounds.Width / monitor.DpiScale;
        double monBottom = monitor.Bounds.Bottom / monitor.DpiScale;

        Left = Math.Round(monLeft + (monWidth - Width) * 0.5);
        Top = Math.Round(monBottom - Height - 118);

        _hideTimer.Stop();
        if (!IsVisible) Show();
        ApplyDwmAcrylic(isDarkMode);
        _hideTimer.Start();
    }

    private void ApplyTheme(bool isDark)
    {
        var ink = Freeze(isDark ? Color.FromArgb(0xF4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xEB, 0x14, 0x16, 0x1C));
        SpeakerBodyPath.Fill = ink;
        Wave1Path.Stroke = ink;
        Wave2Path.Stroke = ink;
        Wave3Path.Stroke = ink;
        VolumeLabel.Foreground = ink;
        HudCard.Background = Freeze(isDark ? Color.FromArgb(0x40, 0x1C, 0x1E, 0x28) : Color.FromArgb(0x52, 0xF8, 0xFA, 0xFF));
    }

    private void ApplyDwmAcrylic(bool isDark)
    {
        if (_selfHwnd == 0) return;
        try
        {
            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
            int backdrop = DWMSBT_TRANSIENTWINDOW;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            int borderColor = isDark ? 0x004A4644 : 0x00D8D4D0;
            DwmSetWindowAttribute(_selfHwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch { }
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
