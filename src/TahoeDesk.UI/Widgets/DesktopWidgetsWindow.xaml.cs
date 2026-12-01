using System;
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

namespace TahoeDesk.UI.Widgets;

/// <summary>
/// Authentic macOS Sonoma/Tahoe Desktop Widgets stack (Calendar + Analog Clock pair,
/// Apple Activity-Ring System Monitor, and Apple Notes golden-header card), pinned cleanly
/// at HWND_BOTTOM right above the wallpaper.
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

    public DesktopWidgetsWindow(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;
        InitializeComponent();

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

        if (!string.Equals(NotesTextBox.Text, settings.DesktopNotesText, StringComparison.Ordinal))
        {
            _suppressNoteChange = true;
            NotesTextBox.Text = settings.DesktopNotesText;
            _suppressNoteChange = false;
        }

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
        Left = Math.Round(Math.Clamp(targetLeft, monLeft + 8, Math.Max(monLeft + 8, monLeft + monW - Width - 8)));
        Top = Math.Round(Math.Clamp(targetTop, monTop + 34, Math.Max(monTop + 34, monTop + monH - 180)));
    }

    private void ApplyTheme(bool isDark)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        var cardBg = new LinearGradientBrush(
            isDark ? Color.FromArgb(0xC6, 0x22, 0x26, 0x33) : Color.FromArgb(0xD8, 0xFC, 0xFD, 0xFF),
            isDark ? Color.FromArgb(0xB4, 0x16, 0x18, 0x22) : Color.FromArgb(0xC4, 0xEB, 0xF0, 0xF8),
            90);
        cardBg.Freeze();
        var border = Freeze(isDark ? Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x30, 0x00, 0x00, 0x00));
        var fg = Freeze(isDark ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        var subtle = Freeze(isDark ? Color.FromArgb(0xA4, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x88, 0x12, 0x13, 0x18));

        CalWidgetShadow.Background = cardBg;
        CalWidgetShadow.BorderBrush = border;
        ClockWidgetShadow.Background = cardBg;
        ClockWidgetShadow.BorderBrush = border;
        SystemWidgetShadow.Background = cardBg;
        SystemWidgetShadow.BorderBrush = border;
        NotesWidgetShadow.Background = cardBg;
        NotesWidgetShadow.BorderBrush = border;

        ClockDialBg.Fill = Freeze(isDark ? Color.FromArgb(0x36, 0x0C, 0x0E, 0x14) : Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        ClockDialBg.Stroke = border;

        Resources["WgFgBrush"] = fg;
        Resources["WgSubtleBrush"] = subtle;
        Resources["WgRingTrackBrush"] = Freeze(isDark ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1E, 0x00, 0x00, 0x00));
        Resources["WgInnerPillBrush"] = Freeze(isDark ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x00, 0x00, 0x00));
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
        const double cx = 29.0, cy = 29.0, r = 23.2;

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
        if (_suppressNoteChange) return;
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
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
