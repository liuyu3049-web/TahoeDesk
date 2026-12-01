using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Widgets;

/// <summary>
/// Authentic macOS Tahoe Desktop Widgets coordinator managing 4 independent floating Win11 Acrylic
/// rounded cards (Calendar, Analog Clock, Activity-Ring System Monitor, and Flush-Header Apple Notes)
/// pinned at HWND_BOTTOM with 60fps real-time wallpaper blur, crisp bold typography, true transparent gaps,
/// and atomic Win32 DeferWindowPos group dragging.
/// </summary>
public sealed class DesktopWidgetsWindow
{
    private const double SmallCardSize = 136;
    private const double WideCardWidth = 282;
    private const double SystemCardHeight = 138;
    private const double NotesCardHeight = 146;
    private const double CardGap = 10;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    private readonly LiveSystemMetricsProvider _metricsProvider = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _metricsTimer;
    private readonly DispatcherTimer _notesSaveTimer;

    private readonly WidgetCardWindow _calWin;
    private readonly WidgetCardWindow _clockWin;
    private readonly WidgetCardWindow _sysWin;
    private readonly WidgetCardWindow _notesWin;

    // Live UI elements
    private readonly Border _calRoot;
    private readonly TextBlock _calWeekdayMonthText;
    private readonly TextBlock _calDayNumberText;
    private readonly TextBlock _calYearText;

    private readonly Border _clockRoot;
    private readonly Ellipse _clockDialBg;
    private readonly TextBlock[] _clockNumerals;
    private readonly Ellipse[] _clockDots;
    private readonly Line _hourHand;
    private readonly Line _minuteHand;
    private readonly RotateTransform _hourAngle;
    private readonly RotateTransform _minuteAngle;
    private readonly RotateTransform _secondAngle;
    private readonly TextBlock _clockDigitalMiniText;

    private readonly Border _sysRoot;
    private readonly Ellipse[] _ringTracks;
    private readonly Path _cpuArcPath;
    private readonly Path _ramArcPath;
    private readonly Path _diskArcPath;
    private readonly TextBlock _cpuValueText;
    private readonly TextBlock _ramValueText;
    private readonly TextBlock _diskValueText;
    private readonly TextBlock[] _ringLabels;
    private readonly Border _netPill;
    private readonly TextBlock _netValueText;
    private readonly TextBlock _ramDetailText;

    private readonly Grid _notesRoot;
    private readonly Border _notesBodySurface;
    private readonly TextBox _notesTextBox;
    private readonly TextBlock _notesPlaceholder;

    private MonitorContext _monitor;
    private GlassSettings _settings;
    private bool _isDarkMode;
    private bool _isShown;
    private bool _closed;
    private bool _suppressNoteChange;

    // Atomic multi-window drag state
    private UIElement? _dragCaptureSource;
    private POINT _dragStartCursorPx;
    private readonly List<(WidgetCardWindow Win, int StartLeftPx, int StartTopPx)> _dragTargets = new(4);
    private double _groupLeftDip;
    private double _groupTopDip;

    public DesktopWidgetsWindow(MonitorContext monitor, DxgiBackdropSampler? sampler, GlassSettings settings, bool isDarkMode)
    {
        _ = sampler; // Native Win11 Acrylic provides real-time 60fps GPU wallpaper blur with zero self-capture
        _monitor = monitor;
        _settings = settings;
        _isDarkMode = isDarkMode;

        // 1. Calendar Card (136x136)
        _calWeekdayMonthText = new TextBlock
        {
            Text = "周二 · 12月",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = Freeze(Color.FromRgb(0xFF, 0x3B, 0x30)),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _calDayNumberText = new TextBlock
        {
            Text = "1",
            FontSize = 54,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, -4, 0, -2)
        };
        Typography.SetNumeralAlignment(_calDayNumberText, FontNumeralAlignment.Tabular);

        _calYearText = new TextBlock
        {
            Text = "2026 年",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var calStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _calWeekdayMonthText, _calDayNumberText, _calYearText }
        };
        _calRoot = new Border { Cursor = Cursors.SizeAll, Child = calStack };
        WireDrag(_calRoot);
        _calWin = new WidgetCardWindow(SmallCardSize, SmallCardSize, _calRoot, isDarkMode, settings.OpacityPreset);

        // 2. Analog Clock Card (136x136)
        _clockDialBg = new Ellipse
        {
            Width = 110,
            Height = 110,
            StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dialCanvas = new Canvas
        {
            Width = 110,
            Height = 110,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _clockNumerals =
        [
            CreateDialNumeral("12", 45, 5, 20),
            CreateDialNumeral("3", 90, 47, 14),
            CreateDialNumeral("6", 48, 89, 14),
            CreateDialNumeral("9", 6, 47, 14)
        ];
        foreach (var num in _clockNumerals) dialCanvas.Children.Add(num);

        // Exact 1,2,4,5,7,8,10,11 dot positions on radius 44 around (55,55)
        int[] dotHours = [1, 2, 4, 5, 7, 8, 10, 11];
        _clockDots = new Ellipse[dotHours.Length];
        for (int i = 0; i < dotHours.Length; i++)
        {
            double rad = (dotHours[i] * 30.0 - 90.0) * Math.PI / 180.0;
            double x = 55.0 + 44.0 * Math.Cos(rad) - 1.5;
            double y = 55.0 + 44.0 * Math.Sin(rad) - 1.5;
            var dot = new Ellipse { Width = 3.0, Height = 3.0 };
            Canvas.SetLeft(dot, x);
            Canvas.SetTop(dot, y);
            _clockDots[i] = dot;
            dialCanvas.Children.Add(dot);
        }

        _clockDigitalMiniText = new TextBlock
        {
            Text = "15:00",
            Width = 44,
            TextAlignment = TextAlignment.Center,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        Typography.SetNumeralAlignment(_clockDigitalMiniText, FontNumeralAlignment.Tabular);
        Canvas.SetLeft(_clockDigitalMiniText, 33);
        Canvas.SetTop(_clockDigitalMiniText, 68);
        dialCanvas.Children.Add(_clockDigitalMiniText);

        _hourAngle = new RotateTransform(0, 55, 55);
        _minuteAngle = new RotateTransform(0, 55, 55);
        _secondAngle = new RotateTransform(0, 55, 55);

        _hourHand = new Line
        {
            X1 = 55, Y1 = 55, X2 = 55, Y2 = 29,
            StrokeThickness = 3.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = _hourAngle
        };
        _minuteHand = new Line
        {
            X1 = 55, Y1 = 55, X2 = 55, Y2 = 19,
            StrokeThickness = 2.4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = _minuteAngle
        };
        var secondHand = new Line
        {
            X1 = 55, Y1 = 64, X2 = 55, Y2 = 15,
            Stroke = Freeze(Color.FromRgb(0xFF, 0x8A, 0x00)),
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = _secondAngle
        };
        var centerHub = new Ellipse
        {
            Width = 6.6,
            Height = 6.6,
            Fill = Freeze(Color.FromRgb(0xFF, 0x8A, 0x00))
        };
        Canvas.SetLeft(centerHub, 51.7);
        Canvas.SetTop(centerHub, 51.7);

        dialCanvas.Children.Add(_hourHand);
        dialCanvas.Children.Add(_minuteHand);
        dialCanvas.Children.Add(secondHand);
        dialCanvas.Children.Add(centerHub);

        var clockGrid = new Grid { Children = { _clockDialBg, dialCanvas } };
        _clockRoot = new Border { Cursor = Cursors.SizeAll, Child = clockGrid };
        WireDrag(_clockRoot);
        _clockWin = new WidgetCardWindow(SmallCardSize, SmallCardSize, _clockRoot, isDarkMode, settings.OpacityPreset);

        // 3. System Telemetry Card (282x138)
        var (cpuPanel, cpuTrack, cpuArc, cpuVal, cpuLbl) = CreateRingColumn("CPU", Color.FromRgb(0x0A, 0x84, 0xFF));
        var (ramPanel, ramTrack, ramArc, ramVal, ramLbl) = CreateRingColumn("内存", Color.FromRgb(0x34, 0xC7, 0x59));
        var (diskPanel, diskTrack, diskArc, diskVal, diskLbl) = CreateRingColumn("系统盘", Color.FromRgb(0xFF, 0x9F, 0x0A));

        _ringTracks = [cpuTrack, ramTrack, diskTrack];
        _cpuArcPath = cpuArc;
        _ramArcPath = ramArc;
        _diskArcPath = diskArc;
        _cpuValueText = cpuVal;
        _ramValueText = ramVal;
        _diskValueText = diskVal;
        _ringLabels = [cpuLbl, ramLbl, diskLbl];

        var ringsGrid = new UniformGrid { Columns = 3, Rows = 1, Margin = new Thickness(0, 0, 0, 9) };
        ringsGrid.Children.Add(cpuPanel);
        ringsGrid.Children.Add(ramPanel);
        ringsGrid.Children.Add(diskPanel);

        _netValueText = new TextBlock
        {
            Text = "↓ 0 KB/s  ↑ 0 KB/s",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_netValueText, FontNumeralAlignment.Tabular);

        _ramDetailText = new TextBlock
        {
            Text = "-- GB",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(_ramDetailText, FontNumeralAlignment.Tabular);
        DockPanel.SetDock(_ramDetailText, System.Windows.Controls.Dock.Right);

        var netDock = new DockPanel { LastChildFill = true };
        netDock.Children.Add(_ramDetailText);
        netDock.Children.Add(_netValueText);

        _netPill = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5, 10, 5),
            Child = netDock
        };

        var sysStack = new StackPanel
        {
            Margin = new Thickness(14, 12, 14, 11),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { ringsGrid, _netPill }
        };
        _sysRoot = new Border { Cursor = Cursors.SizeAll, Child = sysStack };
        WireDrag(_sysRoot);
        _sysWin = new WidgetCardWindow(WideCardWidth, SystemCardHeight, _sysRoot, isDarkMode, settings.OpacityPreset);

        // 4. Apple Notes Card (282x146) — Full-bleed flush golden header clipped 1:1 by DWM DWMWCP_ROUND!
        var notesHeaderBg = new LinearGradientBrush(
            Color.FromRgb(0xF8, 0xCC, 0x46),
            Color.FromRgb(0xE8, 0xAB, 0x1E),
            90);
        notesHeaderBg.Freeze();

        var notesTitle = new TextBlock
        {
            Text = "备忘录",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = Freeze(Color.FromRgb(0x2A, 0x1F, 0x04)),
            VerticalAlignment = VerticalAlignment.Center
        };
        var notesDragHint = new TextBlock
        {
            Text = "⋮⋮ 拖动",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Foreground = Freeze(Color.FromArgb(0xC8, 0x2A, 0x1F, 0x04)),
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(notesDragHint, System.Windows.Controls.Dock.Right);
        var notesHeaderDock = new DockPanel { LastChildFill = true };
        notesHeaderDock.Children.Add(notesDragHint);
        notesHeaderDock.Children.Add(notesTitle);

        var notesHeader = new Border
        {
            Height = 35,
            Padding = new Thickness(13, 0, 12, 0),
            Background = notesHeaderBg,
            BorderBrush = Freeze(Color.FromArgb(0x4A, 0x9A, 0x6A, 0x00)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Cursor = Cursors.SizeAll,
            Child = notesHeaderDock
        };
        WireDrag(notesHeader);

        _notesPlaceholder = new TextBlock
        {
            Text = "点击输入随手记…",
            FontSize = 12.5,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            Margin = new Thickness(14, 10, 14, 10),
            IsHitTestVisible = false
        };

        _notesTextBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(12, 9, 12, 10),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI")
        };
        _notesTextBox.TextChanged += OnNotesTextChanged;

        var notesBodyGrid = new Grid { Children = { _notesPlaceholder, _notesTextBox } };
        _notesBodySurface = new Border { Child = notesBodyGrid };

        _notesRoot = new Grid();
        _notesRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _notesRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(notesHeader, 0);
        Grid.SetRow(_notesBodySurface, 1);
        _notesRoot.Children.Add(notesHeader);
        _notesRoot.Children.Add(_notesBodySurface);

        _notesWin = new WidgetCardWindow(WideCardWidth, NotesCardHeight, _notesRoot, isDarkMode, settings.OpacityPreset);

        // Timers
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _metricsTimer.Tick += (_, _) => _ = RefreshMetricsAsync();

        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _notesSaveTimer.Tick += (_, _) =>
        {
            _notesSaveTimer.Stop();
            SettingsUpdated?.Invoke(_settings with { DesktopNotesText = _notesTextBox.Text });
        };

        ApplySettings(monitor, settings, isDarkMode);
    }

    public event Action<GlassSettings>? SettingsUpdated;

    public void Show()
    {
        if (_closed) return;
        _isShown = true;
        SyncVisibilityAndPositions();
        UpdateClock();
        _clockTimer.Start();
        if (_settings.WidgetSystemMonitorEnabled)
        {
            _ = RefreshMetricsAsync();
            _metricsTimer.Start();
        }
    }

    public void ApplySettings(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        if (_closed) return;
        _monitor = monitor;
        _settings = settings;
        _isDarkMode = isDarkMode;

        if (!string.Equals(_notesTextBox.Text, settings.DesktopNotesText, StringComparison.Ordinal))
        {
            _suppressNoteChange = true;
            _notesTextBox.Text = settings.DesktopNotesText;
            _suppressNoteChange = false;
        }
        UpdateNotesPlaceholder();

        ApplyTheme(isDarkMode);
        ComputeGroupOriginFromSettings();

        if (_isShown)
        {
            SyncVisibilityAndPositions();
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
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _clockTimer.Stop();
        _metricsTimer.Stop();
        _notesSaveTimer.Stop();

        foreach (var w in AllWindows())
        {
            try { w.Close(); } catch { }
        }
    }

    private IEnumerable<WidgetCardWindow> AllWindows()
    {
        yield return _calWin;
        yield return _clockWin;
        yield return _sysWin;
        yield return _notesWin;
    }

    private void ComputeGroupOriginFromSettings()
    {
        double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
        double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
        double monW = _monitor.Bounds.Width / _monitor.DpiScale;
        double monH = _monitor.Bounds.Height / _monitor.DpiScale;

        double targetLeft = monLeft + Math.Clamp(_settings.WidgetLeftRatio, 0.0, 0.94) * monW;
        double targetTop = monTop + Math.Clamp(_settings.WidgetTopRatio, 0.03, 0.85) * monH;
        _groupLeftDip = Math.Round(Math.Clamp(targetLeft, monLeft + 8, Math.Max(monLeft + 8, monLeft + monW - WideCardWidth - 8)));
        _groupTopDip = Math.Round(Math.Clamp(targetTop, monTop + 36, Math.Max(monTop + 36, monTop + monH - 180)));
    }

    private void SyncVisibilityAndPositions()
    {
        double y = _groupTopDip;

        if (_settings.WidgetClockEnabled)
        {
            _calWin.Left = _groupLeftDip;
            _calWin.Top = y;
            _clockWin.Left = _groupLeftDip + SmallCardSize + CardGap;
            _clockWin.Top = y;
            if (!_calWin.IsVisible) _calWin.Show();
            if (!_clockWin.IsVisible) _clockWin.Show();
            y += SmallCardSize + CardGap;
        }
        else
        {
            if (_calWin.IsVisible) _calWin.Hide();
            if (_clockWin.IsVisible) _clockWin.Hide();
        }

        if (_settings.WidgetSystemMonitorEnabled)
        {
            _sysWin.Left = _groupLeftDip;
            _sysWin.Top = y;
            if (!_sysWin.IsVisible) _sysWin.Show();
            y += SystemCardHeight + CardGap;
        }
        else if (_sysWin.IsVisible)
        {
            _sysWin.Hide();
        }

        if (_settings.WidgetNotesEnabled)
        {
            _notesWin.Left = _groupLeftDip;
            _notesWin.Top = y;
            if (!_notesWin.IsVisible) _notesWin.Show();
        }
        else if (_notesWin.IsVisible)
        {
            _notesWin.Hide();
        }
    }

    private void ApplyTheme(bool isDark)
    {
        foreach (var w in AllWindows()) w.ApplyTheme(isDark, _settings.OpacityPreset);

        // Keep WPF root surfaces transparent so Win11 always-on Acrylic shines cleanly without double opacity!
        var cardTint = Brushes.Transparent;
        var notesTint = Freeze(isDark ? Color.FromArgb(0x18, 0x18, 0x1A, 0x22) : Color.FromArgb(0x18, 0xFF, 0xFE, 0xF8));
        var fg = Freeze(isDark ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF5, 0x10, 0x12, 0x18));
        var subtle = Freeze(isDark ? Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x14, 0x16, 0x20));
        var placeholderBrush = Freeze(isDark ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x82, 0x14, 0x16, 0x20));
        var dialFill = Freeze(isDark ? Color.FromArgb(0x40, 0x10, 0x12, 0x1A) : Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF));
        var dialBorder = Freeze(isDark ? Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        var ringTrack = Freeze(isDark ? Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x2A, 0x00, 0x00, 0x00));
        var pillBg = Freeze(isDark ? Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x20, 0x00, 0x00, 0x00));

        _calRoot.Background = cardTint;
        _calDayNumberText.Foreground = fg;
        _calYearText.Foreground = subtle;

        _clockRoot.Background = cardTint;
        _clockDialBg.Fill = dialFill;
        _clockDialBg.Stroke = dialBorder;
        foreach (var n in _clockNumerals) n.Foreground = fg;
        foreach (var d in _clockDots) d.Fill = subtle;
        _hourHand.Stroke = fg;
        _minuteHand.Stroke = fg;
        _clockDigitalMiniText.Foreground = subtle;

        _sysRoot.Background = cardTint;
        foreach (var t in _ringTracks) t.Stroke = ringTrack;
        _cpuValueText.Foreground = fg;
        _ramValueText.Foreground = fg;
        _diskValueText.Foreground = fg;
        foreach (var lbl in _ringLabels) lbl.Foreground = subtle;
        _netPill.Background = pillBg;
        _netValueText.Foreground = fg;
        _ramDetailText.Foreground = subtle;

        _notesBodySurface.Background = notesTint;
        _notesTextBox.Foreground = fg;
        _notesTextBox.CaretBrush = fg;
        _notesPlaceholder.Foreground = placeholderBrush;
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
        _calWeekdayMonthText.Text = $"{weekday} · {now.Month}月";
        _calDayNumberText.Text = now.Day.ToString();
        _calYearText.Text = $"{now.Year} 年";

        _clockDigitalMiniText.Text = now.ToString("HH:mm");
        _secondAngle.Angle = now.Second * 6.0;
        _minuteAngle.Angle = (now.Minute + now.Second / 60.0) * 6.0;
        _hourAngle.Angle = ((now.Hour % 12) + now.Minute / 60.0) * 30.0;
    }

    private async Task RefreshMetricsAsync()
    {
        if (_closed || !_sysWin.IsVisible || !_settings.WidgetSystemMonitorEnabled) return;
        var m = await Task.Run(() => _metricsProvider.Sample());
        if (_closed || !_sysWin.IsVisible) return;

        _cpuValueText.Text = $"{m.CpuPercent}%";
        _cpuArcPath.Data = BuildRingArc(m.CpuPercent);

        _ramValueText.Text = $"{m.MemoryPercent}%";
        _ramArcPath.Data = BuildRingArc(m.MemoryPercent);

        _diskValueText.Text = $"{m.SystemDriveUsedPercent}%";
        _diskArcPath.Data = BuildRingArc(m.SystemDriveUsedPercent);

        _netValueText.Text = $"↓ {LiveSystemMetricsProvider.FormatSpeed(m.DownloadBytesPerSec)}  ↑ {LiveSystemMetricsProvider.FormatSpeed(m.UploadBytesPerSec)}";
        _ramDetailText.Text = $"{m.MemoryUsedGb:0.0}/{m.MemoryTotalGb:0.0}G";
    }

    private static Geometry BuildRingArc(int percent)
    {
        double clamped = Math.Clamp(percent, 1, 99.6);
        double angleDeg = clamped / 100.0 * 360.0;
        double rad = (angleDeg - 90.0) * Math.PI / 180.0;
        const double cx = 30.0, cy = 30.0, r = 23.5;

        var start = new Point(cx, cy - r);
        var end = new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
        bool largeArc = angleDeg > 180.0;

        var fig = new PathFigure { StartPoint = start, IsClosed = false };
        fig.Segments.Add(new ArcSegment(end, new Size(r, r), 0, largeArc, SweepDirection.Clockwise, true));
        var geo = new PathGeometry([fig]);
        geo.Freeze();
        return geo;
    }

    private void WireDrag(UIElement element)
    {
        element.MouseLeftButtonDown += OnDragMouseDown;
        element.MouseMove += OnDragMouseMove;
        element.MouseLeftButtonUp += OnDragMouseUp;
        element.LostMouseCapture += OnDragLostCapture;
    }

    private void OnDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || sender is not UIElement el) return;
        if (!GetCursorPos(out _dragStartCursorPx)) return;

        _dragTargets.Clear();
        foreach (var w in AllWindows())
        {
            if (w.IsVisible && w.Hwnd != 0 && GetWindowRect(w.Hwnd, out RECT rc))
            {
                _dragTargets.Add((w, rc.Left, rc.Top));
            }
        }
        if (_dragTargets.Count == 0) return;

        foreach (var (w, _, _) in _dragTargets) w.SetDragging(true);
        _dragCaptureSource = el;
        el.CaptureMouse();
        e.Handled = true;
    }

    private void OnDragMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCaptureSource is null || _dragTargets.Count == 0) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDrag();
            return;
        }
        if (!GetCursorPos(out POINT cur)) return;

        int dx = cur.X - _dragStartCursorPx.X;
        int dy = cur.Y - _dragStartCursorPx.Y;

        nint hdwp = BeginDeferWindowPos(_dragTargets.Count);
        if (hdwp != 0)
        {
            foreach (var (win, startL, startT) in _dragTargets)
            {
                hdwp = DeferWindowPos(hdwp, win.Hwnd, 0, startL + dx, startT + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            EndDeferWindowPos(hdwp);
        }
    }

    private void OnDragMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragCaptureSource is null) return;
        FinishDrag();
        e.Handled = true;
    }

    private void OnDragLostCapture(object sender, MouseEventArgs e)
    {
        if (_dragCaptureSource is not null)
        {
            FinishDrag();
        }
    }

    private void FinishDrag()
    {
        var src = _dragCaptureSource;
        _dragCaptureSource = null;
        if (src is not null && src.IsMouseCaptured)
        {
            src.ReleaseMouseCapture();
        }

        if (_dragTargets.Count == 0) return;

        // Read final top-left anchor from the highest-positioned visible card in the stack
        int minLeftPx = int.MaxValue;
        int minTopPx = int.MaxValue;
        foreach (var (win, _, _) in _dragTargets)
        {
            win.SetDragging(false);
            if (win.Hwnd != 0 && GetWindowRect(win.Hwnd, out RECT rc))
            {
                if (rc.Left < minLeftPx) minLeftPx = rc.Left;
                if (rc.Top < minTopPx) minTopPx = rc.Top;
            }
        }
        _dragTargets.Clear();

        if (minLeftPx == int.MaxValue) return;

        double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
        double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
        double monW = Math.Max(1, _monitor.Bounds.Width / _monitor.DpiScale);
        double monH = Math.Max(1, _monitor.Bounds.Height / _monitor.DpiScale);

        double finalLeftDip = minLeftPx / _monitor.DpiScale;
        double finalTopDip = minTopPx / _monitor.DpiScale;

        double lr = Math.Clamp((finalLeftDip - monLeft) / monW, 0.0, 0.94);
        double tr = Math.Clamp((finalTopDip - monTop) / monH, 0.03, 0.85);
        _settings = _settings with { WidgetLeftRatio = Math.Round(lr, 4), WidgetTopRatio = Math.Round(tr, 4) };
        ComputeGroupOriginFromSettings();
        SyncVisibilityAndPositions();
        SettingsUpdated?.Invoke(_settings);
    }

    private void OnNotesTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateNotesPlaceholder();
        if (_suppressNoteChange) return;
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private void UpdateNotesPlaceholder()
    {
        _notesPlaceholder.Visibility = string.IsNullOrEmpty(_notesTextBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock CreateDialNumeral(string text, double left, double top, double width)
    {
        var tb = new TextBlock
        {
            Text = text,
            Width = width,
            TextAlignment = TextAlignment.Center,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI")
        };
        Canvas.SetLeft(tb, left);
        Canvas.SetTop(tb, top);
        return tb;
    }

    private static (StackPanel Panel, Ellipse Track, Path Arc, TextBlock Value, TextBlock Label) CreateRingColumn(string title, Color accent)
    {
        var track = new Ellipse { StrokeThickness = 6.0, Margin = new Thickness(3.5) };
        var arc = new Path
        {
            Stroke = Freeze(accent),
            StrokeThickness = 6.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        var value = new TextBlock
        {
            Text = "0%",
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);

        var ringGrid = new Grid { Width = 60, Height = 60 };
        ringGrid.Children.Add(track);
        ringGrid.Children.Add(arc);
        ringGrid.Children.Add(value);

        var label = new TextBlock
        {
            Text = title,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { ringGrid, label }
        };
        return (panel, track, arc, value, label);
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint BeginDeferWindowPos(int nNumWindows);

    [DllImport("user32.dll")]
    private static extern nint DeferWindowPos(nint hWinPosInfo, nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndDeferWindowPos(nint hWinPosInfo);
}
