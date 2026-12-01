using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.UI.Notifications;

/// <summary>
/// macOS-style translucent Liquid Glass 16-segment Volume / Mute HUD overlay.
/// Click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW), zero polling, auto-fades in 1.3s.
/// </summary>
public partial class VolumeHudWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const nint WS_EX_TRANSPARENT = 0x00000020;

    private readonly Border[] _segments = new Border[16];
    private readonly DispatcherTimer _hideTimer;
    private bool _isDarkMode = true;

    public VolumeHudWindow()
    {
        InitializeComponent();

        for (int i = 0; i < _segments.Length; i++)
        {
            var seg = new Border
            {
                CornerRadius = new CornerRadius(2.5),
                Margin = new Thickness(1.2, 0, 1.2, 0)
            };
            _segments[i] = seg;
            SegmentsGrid.Children.Add(seg);
        }

        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fadeOut = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (Opacity < 0.05) Hide();
            };
            BeginAnimation(OpacityProperty, fadeOut);
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                nint ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT);
            }
        };
    }

    public void ShowVolume(MonitorContext monitor, int percent, bool isMuted, bool isDarkMode)
    {
        _isDarkMode = isDarkMode;
        ApplyTheme(isDarkMode);

        int clamped = Math.Clamp(percent, 0, 100);
        SpeakerGlyph.Text = isMuted || clamped == 0 ? "🔇" : (clamped < 35 ? "🔈" : (clamped < 70 ? "🔉" : "🔊"));
        VolumeLabel.Text = isMuted ? "静音" : $"{clamped}%";

        int litCount = isMuted ? 0 : (int)Math.Round(clamped / 100.0 * _segments.Length);
        var litBrush = Freeze(isDarkMode ? Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xEC, 0x16, 0x18, 0x20));
        var dimBrush = Freeze(isDarkMode ? Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));

        for (int i = 0; i < _segments.Length; i++)
        {
            _segments[i].Background = i < litCount ? litBrush : dimBrush;
        }

        double monLeft = monitor.Bounds.Left / monitor.DpiScale;
        double monWidth = monitor.Bounds.Width / monitor.DpiScale;
        double monBottom = monitor.Bounds.Bottom / monitor.DpiScale;

        Left = monLeft + (monWidth - Width) * 0.5;
        Top = monBottom - Height - 118;

        _hideTimer.Stop();
        BeginAnimation(OpacityProperty, null);

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110)));
        }
        else
        {
            Opacity = 1;
        }

        _hideTimer.Start();
    }

    private void ApplyTheme(bool isDark)
    {
        var bg = new LinearGradientBrush(
            isDark ? Color.FromArgb(0xD8, 0x22, 0x25, 0x30) : Color.FromArgb(0xE8, 0xF8, 0xFA, 0xFF),
            isDark ? Color.FromArgb(0xCC, 0x18, 0x1A, 0x24) : Color.FromArgb(0xDC, 0xE8, 0xEE, 0xF7),
            90);
        bg.Freeze();
        HudCard.Background = bg;
        HudCard.BorderBrush = Freeze(isDark ? Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        VolumeLabel.Foreground = Freeze(isDark ? Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xD0, 0x12, 0x13, 0x18));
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
}
