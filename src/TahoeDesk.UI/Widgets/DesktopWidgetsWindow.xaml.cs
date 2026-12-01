using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Widgets;

/// <summary>
/// Authentic macOS Tahoe real GPU Liquid Glass Desktop Widgets stack (Calendar + Analog Clock pair,
/// Apple Activity-Ring System Monitor, and Squircle-clipped Apple Notes card), pinned at HWND_BOTTOM.
/// Uses cross-row pure wallpaper flank sampling (zero cross-smear), silky Ideal/Grayscale typography,
/// and exact superellipse (p=2.4) Notes clipping matching LiquidGlass.hlsl sdSquircle 1:1.
/// </summary>
public partial class DesktopWidgetsWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_BOTTOM = new(1);

    private readonly LiveSystemMetricsProvider _metricsProvider = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _metricsTimer;
    private readonly DispatcherTimer _notesSaveTimer;

    private MonitorContext _monitor;
    private GlassSettings _settings;
    private bool _suppressNoteChange;

    public DesktopWidgetsWindow(MonitorContext monitor, DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;
        InitializeComponent();

        CalGlass.AttachSampler(sampler);
        ClockGlass.AttachSampler(sampler);
        SystemGlass.AttachSampler(sampler);
        NotesGlass.AttachSampler(sampler);

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _metricsTimer.Tick += (_, _) => _ = RefreshMetricsAsync();

        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _notesSaveTimer.Tick += (_, _) =>
        {
            _notesSaveTimer.Stop();
            SettingsUpdated?.Invoke(_settings with { DesktopNotesText = NotesTextBox.Text });
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                nint ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
                HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
                SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        };

        Loaded += (_, _) =>
        {
            UpdateClock();
            _clockTimer.Start();
            if (_settings.WidgetSystemMonitorEnabled)
            {
                _ = RefreshMetricsAsync();
                _metricsTimer.Start();
            }
        };

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            _metricsTimer.Stop();
            _notesSaveTimer.Stop();
            CalGlass.Dispose();
            ClockGlass.Dispose();
            SystemGlass.Dispose();
            NotesGlass.Dispose();
        };

        ApplySettings(monitor, settings, isDarkMode);
    }

    public event Action<GlassSettings>? SettingsUpdated;

    public void ApplySettings(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;

        ClockCard.Visibility = settings.WidgetClockEnabled ? Visibility.Visible : Visibility.Collapsed;
        SystemCard.Visibility = settings.WidgetSystemMonitorEnabled ? Visibility.Visible : Visibility.Collapsed;
        NotesCard.Visibility = settings.WidgetNotesEnabled ? Visibility.Visible : Visibility.Collapsed;

        CalGlass.OpacityPreset = settings.OpacityPreset;
        ClockGlass.OpacityPreset = settings.OpacityPreset;
        SystemGlass.OpacityPreset = settings.OpacityPreset;
        NotesGlass.OpacityPreset = settings.OpacityPreset;

        if (!string.Equals(NotesTextBox.Text, settings.DesktopNotesText, StringComparison.Ordinal))
        {
            _suppressNoteChange = true;
            NotesTextBox.Text = settings.DesktopNotesText;
            _suppressNoteChange = false;
        }
        UpdateNotesPlaceholder();

        if (IsLoaded)
        {
            if (settings.WidgetSystemMonitorEnabled && !_metricsTimer.IsEnabled)
            {
                _ = RefreshMetricsAsync();
                _metricsTimer.Start();
            }
            else if (!settings.WidgetSystemMonitorEnabled && _metricsTimer.IsEnabled)
            {
                _metricsTimer.Stop();
            }
        }

        ApplyTheme(isDarkMode);
        ApplyPositionFromSettings();
    }

    private void ApplyPositionFromSettings()
    {
        double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
        double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
        double monW = _monitor.Bounds.Width / _monitor.DpiScale;
        double monH = _monitor.Bounds.Height / _monitor.DpiScale;

        double targetLeft = monLeft + Math.Clamp(_settings.WidgetLeftRatio, 0.0, 0.94) * monW;
        double targetTop = monTop + Math.Clamp(_settings.WidgetTopRatio, 0.03, 0.85) * monH;
        Left = Math.Round(Math.Clamp(targetLeft, monLeft + 4, Math.Max(monLeft + 4, monLeft + monW - Width - 4)));
        Top = Math.Round(Math.Clamp(targetTop, monTop + 32, Math.Max(monTop + 32, monTop + monH - 180)));
    }

    private void ApplyTheme(bool isDark)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        CalGlass.IsDarkMode = isDark;
        ClockGlass.IsDarkMode = isDark;
        SystemGlass.IsDarkMode = isDark;
        NotesGlass.IsDarkMode = isDark;

        var fg = Freeze(isDark ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF6, 0x0F, 0x11, 0x17));
        var subtle = Freeze(isDark ? Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xC8, 0x14, 0x16, 0x20));
        var placeholder = Freeze(isDark ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x84, 0x14, 0x16, 0x20));
        var border = Freeze(isDark ? Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x3A, 0x00, 0x00, 0x00));

        ClockDialBg.Fill = Freeze(isDark ? Color.FromArgb(0x46, 0x10, 0x12, 0x1A) : Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
        ClockDialBg.Stroke = border;

        Resources["WgFgBrush"] = fg;
        Resources["WgSubtleBrush"] = subtle;
        Resources["WgPlaceholderBrush"] = placeholder;
        Resources["WgRingTrackBrush"] = Freeze(isDark ? Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
        Resources["WgInnerPillBrush"] = Freeze(isDark ? Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x20, 0x00, 0x00, 0x00));
    }

    private void OnNotesContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = NotesClipContainer.ActualWidth;
        double h = NotesClipContainer.ActualHeight;
        if (w < 8 || h < 8) return;
        NotesClipContainer.Clip = BuildSquircleGeometry(w, h, cornerRadius: 21.2);
    }

    /// <summary>
    /// Generates an exact Apple Squircle superellipse clip (exponent p=2.4) matching
    /// LiquidGlass.hlsl sdSquircle() to subpixel accuracy so the Notes header hugs the
    /// glass rim seamlessly around top-left and top-right corners with zero white gap.
    /// </summary>
    private static Geometry BuildSquircleGeometry(double width, double height, double cornerRadius)
    {
        double r = Math.Min(cornerRadius, Math.Min(width * 0.5, height * 0.5));
        const double exp = 2.0 / 2.4;
        const int steps = 16;

        var pts = new List<Point>((steps + 1) * 4);

        // Top-left corner: (0, r) -> (r, 0)
        for (int i = 0; i <= steps; i++)
        {
            double a = (Math.PI * 0.5) * i / steps;
            double x = r - r * Math.Pow(Math.Cos(a), exp);
            double y = r - r * Math.Pow(Math.Sin(a), exp);
            pts.Add(new Point(x, y));
        }
        // Top-right corner: (w - r, 0) -> (w, r)
        for (int i = 0; i <= steps; i++)
        {
            double a = (Math.PI * 0.5) * i / steps;
            double x = (width - r) + r * Math.Pow(Math.Sin(a), exp);
            double y = r - r * Math.Pow(Math.Cos(a), exp);
            pts.Add(new Point(x, y));
        }
        // Bottom-right corner: (w, h - r) -> (w - r, h)
        for (int i = 0; i <= steps; i++)
        {
            double a = (Math.PI * 0.5) * i / steps;
            double x = (width - r) + r * Math.Pow(Math.Cos(a), exp);
            double y = (height - r) + r * Math.Pow(Math.Sin(a), exp);
            pts.Add(new Point(x, y));
        }
        // Bottom-left corner: (r, h) -> (0, h - r)
        for (int i = 0; i <= steps; i++)
        {
            double a = (Math.PI * 0.5) * i / steps;
            double x = r - r * Math.Pow(Math.Sin(a), exp);
            double y = (height - r) + r * Math.Pow(Math.Cos(a), exp);
            pts.Add(new Point(x, y));
        }

        var fig = new PathFigure { StartPoint = pts[0], IsClosed = true, IsFilled = true };
        fig.Segments.Add(new PolyLineSegment(pts.GetRange(1, pts.Count - 1), isStroked: false));
        var geo = new PathGeometry([fig]);
        geo.Freeze();
        return geo;
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        string weekday = now.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };
        CalWeekdayMonthText.Text = $"{weekday} · {now.Month}月";
        CalDayNumberText.Text = now.Day.ToString();
        CalYearText.Text = $"{now.Year} 年";

        ClockDigitalMiniText.Text = now.ToString("HH:mm");
        SecondAngle.Angle = now.Second * 6.0;
        MinuteAngle.Angle = (now.Minute + now.Second / 60.0) * 6.0;
        HourAngle.Angle = ((now.Hour % 12) + now.Minute / 60.0) * 30.0;
    }

    private async Task RefreshMetricsAsync()
    {
        if (!IsVisible || !_settings.WidgetSystemMonitorEnabled) return;
        var m = await Task.Run(() => _metricsProvider.Sample());
        if (!IsVisible) return;

        CpuValueText.Text = $"{m.CpuPercent}%";
        CpuArcPath.Data = BuildRingArc(m.CpuPercent);

        RamValueText.Text = $"{m.MemoryPercent}%";
        RamArcPath.Data = BuildRingArc(m.MemoryPercent);

        DiskValueText.Text = $"{m.SystemDriveUsedPercent}%";
        DiskArcPath.Data = BuildRingArc(m.SystemDriveUsedPercent);

        NetValueText.Text = $"↓ {LiveSystemMetricsProvider.FormatSpeed(m.DownloadBytesPerSec)}  ↑ {LiveSystemMetricsProvider.FormatSpeed(m.UploadBytesPerSec)}";
        RamDetailText.Text = $"{m.MemoryUsedGb:0.0}/{m.MemoryTotalGb:0.0}G";
    }

    private static Geometry BuildRingArc(int percent)
    {
        double clamped = Math.Clamp(percent, 1, 99.6);
        double angleDeg = clamped / 100.0 * 360.0;
        double rad = (angleDeg - 90.0) * Math.PI / 180.0;
        const double cx = 29.0, cy = 29.0, r = 23.0;

        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
        bool largeArc = angleDeg > 180.0;

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, largeArc, SweepDirection.Clockwise, true));
        var geo = new PathGeometry([fig]);
        geo.Freeze();
        return geo;
    }

    private void OnWidgetDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        try
        {
            DragMove();
            double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
            double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
            double monW = Math.Max(1, _monitor.Bounds.Width / _monitor.DpiScale);
            double monH = Math.Max(1, _monitor.Bounds.Height / _monitor.DpiScale);

            double lr = Math.Clamp((Left - monLeft) / monW, 0.0, 0.94);
            double tr = Math.Clamp((Top - monTop) / monH, 0.03, 0.85);
            _settings = _settings with { WidgetLeftRatio = Math.Round(lr, 4), WidgetTopRatio = Math.Round(tr, 4) };
            SettingsUpdated?.Invoke(_settings);
        }
        catch { }
    }

    private void OnNotesTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateNotesPlaceholder();
        if (_suppressNoteChange) return;
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private void UpdateNotesPlaceholder()
    {
        NotesPlaceholderText.Visibility = string.IsNullOrEmpty(NotesTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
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

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
