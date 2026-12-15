using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.SystemControl;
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
    private static readonly nint HWND_TOP = new(0);
    private static readonly nint HWND_BOTTOM = new(1);

    private bool _raisedForShowDesktop;
    private bool _isDarkMode;
    private bool _glassDarkInk;
    private bool _resizing;
    private Point _resizeStartScreen;
    private double _resizeStartWidth;
    private WeatherForecastSnapshot? _lastWeatherSnapshot;

    private sealed class TodoEntry
    {
        public string Text { get; set; } = string.Empty;
        public bool Done { get; set; }
    }

    private static readonly HttpClient WeatherHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly DxgiBackdropSampler _sampler;
    private readonly LiveSystemMetricsProvider _metricsProvider = new();
    private readonly MediaSessionService _mediaService = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _metricsTimer;
    private readonly DispatcherTimer _mediaTimer;
    private readonly DispatcherTimer _pomoTimer;
    private readonly DispatcherTimer _notesSaveTimer;
    private readonly string _todoFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TahoeDesk",
        "todos.json");
    private readonly List<TodoEntry> _todos = [];

    private MonitorContext _monitor;
    private GlassSettings _settings;
    private bool _suppressNoteChange;
    private int _pomoPresetSeconds = 25 * 60;
    private int _pomoRemainingSeconds = 25 * 60;
    private bool _pomoRunning;
    private DateTimeOffset _lastWeatherFetchUtc = DateTimeOffset.MinValue;
    private byte[]? _lastWgArtBytes;
    private string? _lastWgMediaTitle;
    private string? _lastWgMediaArtist;
    private int _lastCalDay = -1;
    private int _lastClockMinute = -1;
    private int _lastCpuPct = -1;
    private int _lastRamPct = -1;
    private int _lastDiskPct = -1;
    private string _lastAppliedWeatherCity = string.Empty;
    private double? _lastAppliedWeatherLat;
    private double? _lastAppliedWeatherLon;

    public DesktopWidgetsWindow(MonitorContext monitor, DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _sampler = sampler;
        _monitor = monitor;
        _settings = settings;
        InitializeComponent();
        foreach (var gs in GetAllGlassSurfaces())
        {
            gs.AttachSampler(_sampler);
        }

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _metricsTimer.Tick += (_, _) => _ = RefreshMetricsAsync();

        _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _mediaTimer.Tick += (_, _) => _ = RefreshMediaWidgetAsync();

        _pomoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pomoTimer.Tick += (_, _) => TickPomodoro();

        _notesSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _notesSaveTimer.Tick += (_, _) =>
        {
            _notesSaveTimer.Stop();
            SettingsUpdated?.Invoke(_settings with { DesktopNotesText = NotesTextBox.Text });
        };

        LoadTodos();
        UpdatePomodoroText();
        WeatherHeroIconHost.Content = WeatherIconBuilder.Create(WeatherConditionKind.PartlyCloudyDay, 36);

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
            if (_settings.WidgetNowPlayingEnabled)
            {
                _ = RefreshMediaWidgetAsync();
                _mediaTimer.Start();
            }
            if (_settings.WidgetWeatherEnabled)
            {
                _ = RefreshWeatherAsync();
            }
            RebuildTodoList();
        };

        Closed += (_, _) =>
        {
            _clockTimer.Stop();
            _metricsTimer.Stop();
            _mediaTimer.Stop();
            _pomoTimer.Stop();
            _notesSaveTimer.Stop();
        };

        ApplySettings(monitor, settings, isDarkMode);
    }

    public event Action<GlassSettings>? SettingsUpdated;
    public event Action? PomodoroCompleted;
    public event Action<WeatherForecastSnapshot>? WeatherSnapshotUpdated;

    /// <summary>
    /// Stays pinned below all normal windows by default, and rises above the desktop layer
    /// when the user invokes Show Desktop (Win+D) — matching macOS & Atrium Desktop behavior.
    /// </summary>
    public void SetShowDesktopRaised(bool raised)
    {
        if (_raisedForShowDesktop == raised) return;
        _raisedForShowDesktop = raised;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
        {
            SetWindowPos(hwnd, raised ? HWND_TOP : HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        if (raised && _settings.WidgetMaterial == WidgetMaterialMode.Glass)
        {
            Dispatcher.BeginInvoke(() => ApplyTheme(_isDarkMode), DispatcherPriority.Background);
        }
    }

    public void TriggerWeatherRefresh()
    {
        _ = RefreshWeatherAsync(force: true);
    }

    public void ApplySettings(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        bool weatherLocationChanged = !string.Equals(_lastAppliedWeatherCity, settings.WidgetWeatherCity ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || _lastAppliedWeatherLat != settings.WidgetWeatherLatitude
            || _lastAppliedWeatherLon != settings.WidgetWeatherLongitude;

        _monitor = monitor;
        _settings = settings;
        _lastAppliedWeatherCity = settings.WidgetWeatherCity ?? string.Empty;
        _lastAppliedWeatherLat = settings.WidgetWeatherLatitude;
        _lastAppliedWeatherLon = settings.WidgetWeatherLongitude;

        ClockCard.Visibility = settings.WidgetClockEnabled ? Visibility.Visible : Visibility.Collapsed;
        SystemCard.Visibility = settings.WidgetSystemMonitorEnabled ? Visibility.Visible : Visibility.Collapsed;
        NotesCard.Visibility = settings.WidgetNotesEnabled ? Visibility.Visible : Visibility.Collapsed;
        NowPlayingCard.Visibility = settings.WidgetNowPlayingEnabled ? Visibility.Visible : Visibility.Collapsed;
        TodoCard.Visibility = settings.WidgetTodoEnabled ? Visibility.Visible : Visibility.Collapsed;
        PomodoroCard.Visibility = settings.WidgetPomodoroEnabled ? Visibility.Visible : Visibility.Collapsed;
        WeatherCard.Visibility = settings.WidgetWeatherEnabled ? Visibility.Visible : Visibility.Collapsed;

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

            if (settings.WidgetNowPlayingEnabled && !_mediaTimer.IsEnabled)
            {
                _ = RefreshMediaWidgetAsync();
                _mediaTimer.Start();
            }
            else if (!settings.WidgetNowPlayingEnabled && _mediaTimer.IsEnabled)
            {
                _mediaTimer.Stop();
            }

            if (settings.WidgetWeatherEnabled)
            {
                _ = RefreshWeatherAsync(force: weatherLocationChanged);
            }
        }

        _isDarkMode = isDarkMode;
        ApplySizePreset(settings.WidgetSize);
        ApplyTheme(isDarkMode);
        ApplyPositionFromSettings();
    }

    private void ApplySizePreset(WidgetSizePreset preset)
    {
        Width = preset switch
        {
            WidgetSizePreset.Small => 248,
            WidgetSizePreset.Large => 352,
            _ => 296
        };
        bool compact = preset == WidgetSizePreset.Small;
        WeatherMetricsPill.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        WeatherDailyDivider.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        WeatherDailyPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        WeatherTempText.FontSize = preset switch
        {
            WidgetSizePreset.Small => 32,
            WidgetSizePreset.Large => 44,
            _ => 38
        };
    }

    private void OnWindowMouseEnter(object sender, MouseEventArgs e)
    {
        WidgetResizeHandle.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e)
    {
        if (_resizing) return;
        WidgetResizeHandle.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)));
    }

    private void OnResizeHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        _resizing = true;
        _resizeStartScreen = PointToScreen(e.GetPosition(this));
        _resizeStartWidth = Width;
        WidgetResizeHandle.CaptureMouse();
        e.Handled = true;
    }

    private void OnResizeHandleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizing) return;
        Point cur = PointToScreen(e.GetPosition(this));
        double dx = (cur.X - _resizeStartScreen.X) / Math.Max(_monitor.DpiScale, 1.0);
        double targetW = _resizeStartWidth + dx;
        WidgetSizePreset snapped = targetW < 272 ? WidgetSizePreset.Small
            : targetW > 324 ? WidgetSizePreset.Large
            : WidgetSizePreset.Medium;
        if (snapped != _settings.WidgetSize)
        {
            _settings = _settings with { WidgetSize = snapped };
            ApplySizePreset(snapped);
            ApplyPositionFromSettings();
            SettingsUpdated?.Invoke(_settings);
        }
    }

    private void OnResizeHandleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_resizing) return;
        _resizing = false;
        WidgetResizeHandle.ReleaseMouseCapture();
        if (!IsMouseOver)
        {
            WidgetResizeHandle.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200)));
        }
        NotifyAllGlassMoved();
        e.Handled = true;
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
        NotifyAllGlassMoved();
    }

    private LiquidGlassSurface[] GetAllGlassSurfaces() =>
    [
        CalGlass, ClockGlass, SystemGlass, NotesGlass,
        NowPlayingGlass, TodoGlass, PomodoroGlass, WeatherGlass
    ];

    private void NotifyAllGlassMoved()
    {
        foreach (var gs in GetAllGlassSurfaces())
        {
            gs.NotifyMoved();
        }
    }

    private void ApplyTheme(bool isDark)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        Border[] shells = [CalShell, ClockShell, SystemShell, NotesShell, NowPlayingShell, TodoShell, PomodoroShell, WeatherShell];
        LiquidGlassSurface[] glassSurfaces = GetAllGlassSurfaces();
        WidgetMaterialMode mat = _settings.WidgetMaterial;

        bool darkText;
        Brush fg, subtle, placeholder, border, ringTrack, innerPill;

        if (mat == WidgetMaterialMode.Dusk)
        {
            // Dusk (暮色): translucent dark scrim + pure monochrome white ink (macOS dimmed desktop widget style)
            foreach (var gs in glassSurfaces) gs.Visibility = Visibility.Collapsed;
            var duskBg = new LinearGradientBrush(Color.FromArgb(0x8E, 0x16, 0x18, 0x20), Color.FromArgb(0x7C, 0x10, 0x12, 0x18), 90);
            duskBg.Freeze();
            var duskBorder = Freeze(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
            foreach (var s in shells)
            {
                s.Background = duskBg;
                s.BorderBrush = duskBorder;
            }
            darkText = false;
            fg = Freeze(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
            subtle = Freeze(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
            placeholder = Freeze(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
            border = duskBorder;
            ringTrack = Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
            innerPill = Freeze(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
        }
        else if (mat == WidgetMaterialMode.Glass)
        {
            // Glass (液态玻璃): real GPU Liquid Glass blur + real-time desktop wallpaper adaptive ink!
            // Sample the live wallpaper flank beside the widgets ONLY when uncovered by app windows;
            // if a maximized app window covers the flank during startup/hotplug, fall back to the
            // guaranteed-uncovered top wallpaper strip above the widget column (never misled by img0.jpg!).
            double sampleLeft = _settings.WidgetLeftRatio >= 0.45
                ? Math.Max(0.02, _settings.WidgetLeftRatio - 0.08)
                : Math.Min(0.90, _settings.WidgetLeftRatio + 0.24);
            double sampleTop = Math.Clamp(_settings.WidgetTopRatio, 0.04, 0.65);
            int probeX = _monitor.Bounds.Left + (int)Math.Round((sampleLeft + 0.03) * _monitor.Bounds.Width);
            int probeY = _monitor.Bounds.Top + (int)Math.Round((sampleTop + 0.10) * _monitor.Bounds.Height);
            float regionLuma;
            if (IsDesktopWallpaperVisibleAt(probeX, probeY)
                && WallpaperLuminanceSampler.TrySampleLiveMonitorRegionLuminance(_monitor.Bounds, sampleLeft, sampleTop, 0.06, 0.26, out regionLuma))
            {
                // Exact live wallpaper luminance right beside the widget stack
            }
            else if (WallpaperLuminanceSampler.TrySampleLiveMonitorTopStripLuminance(_monitor.Bounds, 32, out float topL, out float topR))
            {
                regionLuma = _settings.WidgetLeftRatio >= 0.45 ? topR : topL;
            }
            else
            {
                regionLuma = WallpaperLuminanceSampler.SampleNormalizedRegionLuminance(
                    _settings.WidgetLeftRatio, _settings.WidgetTopRatio, 0.20, 0.28, fallback: 0.25f);
            }
            _glassDarkInk = TahoeDesk.Core.Glass.AdaptiveInkClassifier.NextDarkInk(_glassDarkInk, regionLuma);
            darkText = _glassDarkInk;

            foreach (var gs in glassSurfaces)
            {
                gs.OpacityPreset = _settings.OpacityPreset;
                // Liquid Glass widgets ALWAYS use luminous crystal-clear glass optics (IsDarkMode = false)
                // so they look unmistakably glassy & vibrant over dark skies rather than dark charcoal like Dusk (暮色),
                // while foreground ink adapts independently to crisp pure white over dark skies!
                gs.IsDarkMode = false;
                gs.Visibility = Visibility.Visible;
                gs.NotifyMoved();
            }

            // GlassSurface renders the full blurred glass, lens rim, and soft shadow; Shell stays transparent hit-test only
            var glassBorder = Freeze(darkText ? Color.FromArgb(0x36, 0x00, 0x00, 0x00) : Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
            foreach (var s in shells)
            {
                s.Background = WindowInteropHelperEx.AcrylicHitTestBrush;
                s.BorderBrush = Brushes.Transparent;
            }

            fg = Freeze(darkText ? Color.FromArgb(0xF0, 0x11, 0x13, 0x17) : Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF));
            subtle = Freeze(darkText ? Color.FromArgb(0xB0, 0x11, 0x13, 0x17) : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
            placeholder = Freeze(darkText ? Color.FromArgb(0x78, 0x11, 0x13, 0x17) : Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
            border = glassBorder;
            ringTrack = Freeze(darkText ? Color.FromArgb(0x2A, 0x00, 0x00, 0x00) : Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF));
            innerPill = Freeze(darkText ? Color.FromArgb(0x1E, 0x00, 0x00, 0x00) : Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            // Color (原色): crisp opaque/frosted macOS cards + dynamic Sky-Gradient Weather Card!
            foreach (var gs in glassSurfaces) gs.Visibility = Visibility.Collapsed;
            foreach (var s in shells)
            {
                WindowInteropHelperEx.ApplyUnifiedShellCard(s, isDark);
            }
            darkText = !isDark;
            fg = Freeze(isDark ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF6, 0x0F, 0x11, 0x17));
            subtle = Freeze(isDark ? Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xC8, 0x14, 0x16, 0x20));
            placeholder = Freeze(isDark ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x84, 0x14, 0x16, 0x20));
            border = Freeze(isDark ? Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x3A, 0x00, 0x00, 0x00));
            ringTrack = Freeze(isDark ? Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
            innerPill = Freeze(isDark ? Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x20, 0x00, 0x00, 0x00));
        }

        ClockDialBg.Fill = Freeze(darkText ? Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x46, 0x10, 0x12, 0x1A));
        ClockDialBg.Stroke = border;

        Resources["WgFgBrush"] = fg;
        Resources["WgSubtleBrush"] = subtle;
        Resources["WgPlaceholderBrush"] = placeholder;
        Resources["WgRingTrackBrush"] = ringTrack;
        Resources["WgInnerPillBrush"] = innerPill;

        ApplyWeatherMaterialSurface(fg, subtle, ringTrack, innerPill);
    }

    private void ApplyWeatherMaterialSurface(Brush defaultFg, Brush defaultSubtle, Brush defaultTrack, Brush defaultPill)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        if (_settings.WidgetMaterial == WidgetMaterialMode.Color)
        {
            // Dynamic macOS Sky-Gradient Weather Face (Atrium widget_weather_face.cpp palettes)
            var (topRgb, botRgb) = GetWeatherSkyGradient(_lastWeatherSnapshot);
            var sky = new LinearGradientBrush(topRgb, botRgb, 90);
            sky.Freeze();
            WeatherShell.Background = sky;
            WeatherShell.BorderBrush = Freeze(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF));

            Resources["WgWeatherFgBrush"] = Freeze(Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF));
            Resources["WgWeatherSubtleBrush"] = Freeze(Color.FromArgb(0xD2, 0xFF, 0xFF, 0xFF));
            Resources["WgWeatherTrackBrush"] = Freeze(Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF));
            Resources["WgWeatherPillBrush"] = Freeze(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        }
        else
        {
            Resources["WgWeatherFgBrush"] = defaultFg;
            Resources["WgWeatherSubtleBrush"] = defaultSubtle;
            Resources["WgWeatherTrackBrush"] = defaultTrack;
            Resources["WgWeatherPillBrush"] = defaultPill;
        }
    }

    private static (Color Top, Color Bottom) GetWeatherSkyGradient(WeatherForecastSnapshot? s)
    {
        if (s is null)
        {
            return (Color.FromRgb(0x2F, 0x7B, 0xD6), Color.FromRgb(0x63, 0xA9, 0xEA));
        }

        return s.ConditionKind switch
        {
            WeatherConditionKind.ClearDay or WeatherConditionKind.PartlyCloudyDay =>
                (Color.FromRgb(0x2F, 0x7B, 0xD6), Color.FromRgb(0x63, 0xA9, 0xEA)),
            WeatherConditionKind.ClearNight or WeatherConditionKind.PartlyCloudyNight =>
                (Color.FromRgb(0x0C, 0x16, 0x31), Color.FromRgb(0x2A, 0x3E, 0x68)),
            WeatherConditionKind.Cloudy or WeatherConditionKind.Fog =>
                s.IsDay
                    ? (Color.FromRgb(0x6A, 0x7E, 0x92), Color.FromRgb(0x98, 0xA8, 0xB8))
                    : (Color.FromRgb(0x26, 0x2F, 0x3C), Color.FromRgb(0x47, 0x52, 0x5F)),
            WeatherConditionKind.Snow =>
                s.IsDay
                    ? (Color.FromRgb(0x7F, 0x95, 0xAC), Color.FromRgb(0xAF, 0xC0, 0xD0))
                    : (Color.FromRgb(0x2B, 0x36, 0x46), Color.FromRgb(0x4C, 0x58, 0x68)),
            _ => s.IsDay
                ? (Color.FromRgb(0x4A, 0x5D, 0x70), Color.FromRgb(0x72, 0x86, 0x99))
                : (Color.FromRgb(0x1D, 0x25, 0x30), Color.FromRgb(0x3A, 0x45, 0x52))
        };
    }

    private void OnNotesContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = NotesClipContainer.ActualWidth;
        double h = NotesClipContainer.ActualHeight;
        if (w < 8 || h < 8) return;
        var geo = new RectangleGeometry(new Rect(0, 0, w, h), 19, 19);
        geo.Freeze();
        NotesClipContainer.Clip = geo;
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        if (now.Day != _lastCalDay)
        {
            _lastCalDay = now.Day;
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
        }

        int minuteKey = now.Hour * 60 + now.Minute;
        if (minuteKey != _lastClockMinute)
        {
            _lastClockMinute = minuteKey;
            ClockDigitalMiniText.Text = now.ToString("HH:mm");
        }
        SecondAngle.Angle = now.Second * 6.0;
        MinuteAngle.Angle = (now.Minute + now.Second / 60.0) * 6.0;
        HourAngle.Angle = ((now.Hour % 12) + now.Minute / 60.0) * 30.0;
    }

    private async Task RefreshMetricsAsync()
    {
        if (!IsVisible || !_settings.WidgetSystemMonitorEnabled) return;
        var m = await Task.Run(() => _metricsProvider.Sample());
        if (!IsVisible) return;

        if (m.CpuPercent != _lastCpuPct)
        {
            _lastCpuPct = m.CpuPercent;
            CpuValueText.Text = $"{m.CpuPercent}%";
            CpuArcPath.Data = BuildRingArc(m.CpuPercent);
        }

        if (m.MemoryPercent != _lastRamPct)
        {
            _lastRamPct = m.MemoryPercent;
            RamValueText.Text = $"{m.MemoryPercent}%";
            RamArcPath.Data = BuildRingArc(m.MemoryPercent);
        }

        if (m.SystemDriveUsedPercent != _lastDiskPct)
        {
            _lastDiskPct = m.SystemDriveUsedPercent;
            DiskValueText.Text = $"{m.SystemDriveUsedPercent}%";
            DiskArcPath.Data = BuildRingArc(m.SystemDriveUsedPercent);
        }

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
            if (_settings.WidgetMaterial == WidgetMaterialMode.Glass)
            {
                ApplyTheme(_isDarkMode);
            }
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

    private async Task RefreshMediaWidgetAsync()
    {
        if (!IsVisible || !_settings.WidgetNowPlayingEnabled) return;
        // Pass cached title/artist/thumbnail so WinRT SMTC does NOT re-stream album art every 2.5s!
        var info = await _mediaService.GetCurrentMediaAsync(_lastWgMediaTitle, _lastWgMediaArtist, _lastWgArtBytes).ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (info.HasMedia)
            {
                _lastWgMediaTitle = info.Title;
                _lastWgMediaArtist = info.Artist;
                if (!string.Equals(WgMediaTitle.Text, info.Title, StringComparison.Ordinal)) WgMediaTitle.Text = info.Title;
                string artist = string.IsNullOrWhiteSpace(info.Artist) ? "正在播放" : info.Artist;
                if (!string.Equals(WgMediaArtist.Text, artist, StringComparison.Ordinal)) WgMediaArtist.Text = artist;
                string playGlyph = info.IsPlaying ? "⏸" : "▶";
                if (!Equals(WgMediaPlayBtn.Content, playGlyph)) WgMediaPlayBtn.Content = playGlyph;
                UpdateMediaArt(info.ThumbnailBytes);
            }
            else
            {
                _lastWgMediaTitle = null;
                _lastWgMediaArtist = null;
                if (!string.Equals(WgMediaTitle.Text, "暂无媒体播放", StringComparison.Ordinal)) WgMediaTitle.Text = "暂无媒体播放";
                if (!string.Equals(WgMediaArtist.Text, "打开播放器自动同步", StringComparison.Ordinal)) WgMediaArtist.Text = "打开播放器自动同步";
                if (!Equals(WgMediaPlayBtn.Content, "▶")) WgMediaPlayBtn.Content = "▶";
                UpdateMediaArt(null);
            }
        });
    }

    private void UpdateMediaArt(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            _lastWgArtBytes = null;
            WgMediaArt.Source = null;
            WgMediaFallbackGlyph.Visibility = Visibility.Visible;
            return;
        }
        if (_lastWgArtBytes is not null && _lastWgArtBytes.Length == bytes.Length && _lastWgArtBytes.AsSpan().SequenceEqual(bytes))
        {
            return;
        }
        _lastWgArtBytes = bytes;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 128;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            WgMediaArt.Source = bmp;
            WgMediaFallbackGlyph.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private async void OnWgMediaPrevClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.PreviousTrackAsync();
        await Task.Delay(220);
        await RefreshMediaWidgetAsync();
    }

    private async void OnWgMediaPlayPauseClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.TogglePlayPauseAsync();
        await Task.Delay(220);
        await RefreshMediaWidgetAsync();
    }

    private async void OnWgMediaNextClick(object sender, RoutedEventArgs e)
    {
        await _mediaService.NextTrackAsync();
        await Task.Delay(220);
        await RefreshMediaWidgetAsync();
    }

    private void LoadTodos()
    {
        try
        {
            if (File.Exists(_todoFilePath))
            {
                var loaded = JsonSerializer.Deserialize<List<TodoEntry>>(File.ReadAllText(_todoFilePath));
                if (loaded is not null)
                {
                    _todos.Clear();
                    _todos.AddRange(loaded);
                }
            }
        }
        catch { }
    }

    private void SaveTodos()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_todoFilePath)!);
            File.WriteAllText(_todoFilePath, JsonSerializer.Serialize(_todos));
        }
        catch { }
    }

    private void RebuildTodoList()
    {
        TodoItemsPanel.Children.Clear();
        int remaining = _todos.Count(t => !t.Done);
        TodoCountText.Text = $"{remaining} 项待办";

        var fg = Resources["WgFgBrush"] as Brush ?? Brushes.White;
        var subtle = Resources["WgSubtleBrush"] as Brush ?? Brushes.Gray;

        foreach (var entry in _todos.ToList())
        {
            var captured = entry;
            var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 2) };

            var delBtn = new Button
            {
                Content = "×",
                Style = Application.Current.TryFindResource("RoundedGlassButtonStyle") as Style,
                Width = 20,
                Height = 20,
                FontSize = 11,
                Background = Brushes.Transparent,
                Foreground = subtle
            };
            delBtn.Click += (_, _) =>
            {
                _todos.Remove(captured);
                SaveTodos();
                RebuildTodoList();
            };
            DockPanel.SetDock(delBtn, System.Windows.Controls.Dock.Right);
            dock.Children.Add(delBtn);

            var cb = new CheckBox
            {
                IsChecked = captured.Done,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            cb.Checked += (_, _) => { captured.Done = true; SaveTodos(); RebuildTodoList(); };
            cb.Unchecked += (_, _) => { captured.Done = false; SaveTodos(); RebuildTodoList(); };
            DockPanel.SetDock(cb, System.Windows.Controls.Dock.Left);
            dock.Children.Add(cb);

            var txt = new TextBlock
            {
                Text = captured.Text,
                FontSize = 11.5,
                Foreground = captured.Done ? subtle : fg,
                TextDecorations = captured.Done ? TextDecorations.Strikethrough : null,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            dock.Children.Add(txt);
            TodoItemsPanel.Children.Add(dock);
        }
    }

    private void OnTodoInputChanged(object sender, TextChangedEventArgs e)
    {
        TodoInputPlaceholder.Visibility = string.IsNullOrEmpty(TodoInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnTodoInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            string txt = TodoInputBox.Text.Trim();
            if (!string.IsNullOrEmpty(txt))
            {
                _todos.Insert(0, new TodoEntry { Text = txt, Done = false });
                if (_todos.Count > 30) _todos.RemoveAt(_todos.Count - 1);
                TodoInputBox.Text = string.Empty;
                SaveTodos();
                RebuildTodoList();
            }
            e.Handled = true;
        }
    }

    private void SetPomodoroMinutes(int mins)
    {
        _pomoRunning = false;
        _pomoTimer.Stop();
        _pomoPresetSeconds = mins * 60;
        _pomoRemainingSeconds = _pomoPresetSeconds;
        PomoStartBtn.Content = "开始";
        UpdatePomodoroText();
    }

    private void OnPomo25Click(object sender, RoutedEventArgs e) => SetPomodoroMinutes(25);
    private void OnPomo15Click(object sender, RoutedEventArgs e) => SetPomodoroMinutes(15);
    private void OnPomo5Click(object sender, RoutedEventArgs e) => SetPomodoroMinutes(5);

    private void OnPomoToggleClick(object sender, RoutedEventArgs e)
    {
        if (_pomoRunning)
        {
            _pomoRunning = false;
            _pomoTimer.Stop();
            PomoStartBtn.Content = "继续";
        }
        else
        {
            if (_pomoRemainingSeconds <= 0) _pomoRemainingSeconds = _pomoPresetSeconds;
            _pomoRunning = true;
            _pomoTimer.Start();
            PomoStartBtn.Content = "暂停";
        }
    }

    private void OnPomoResetClick(object sender, RoutedEventArgs e) => SetPomodoroMinutes(_pomoPresetSeconds / 60);

    private void TickPomodoro()
    {
        if (_pomoRemainingSeconds > 0)
        {
            _pomoRemainingSeconds--;
            UpdatePomodoroText();
        }
        if (_pomoRemainingSeconds <= 0)
        {
            _pomoRunning = false;
            _pomoTimer.Stop();
            PomoStartBtn.Content = "开始";
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            PomodoroCompleted?.Invoke();
        }
    }

    private void UpdatePomodoroText()
    {
        int m = _pomoRemainingSeconds / 60;
        int s = _pomoRemainingSeconds % 60;
        PomoTimeText.Text = $"{m:00}:{s:00}";
    }

    private void OnWeatherRefreshClick(object sender, RoutedEventArgs e)
    {
        WeatherDescText.Text = "刷新中…";
        _ = RefreshWeatherAsync(force: true);
    }

    private void OnWeatherLocationToggleClick(object sender, RoutedEventArgs e)
    {
        bool opening = WeatherLocationPanel.Visibility != Visibility.Visible;
        WeatherLocationPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        WeatherLocationChevron.Text = opening ? "▴" : "▾";
        WeatherPickerHintText.Visibility = Visibility.Collapsed;
        WeatherCandidatesPanel.Children.Clear();
        WeatherCandidatesPanel.Visibility = Visibility.Collapsed;
        if (opening)
        {
            WeatherCityInputBox.Text = _settings.WidgetWeatherCity ?? string.Empty;
            WeatherCityPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            WeatherCityInputBox.Focus();
            WeatherCityInputBox.SelectAll();
        }
    }

    private void OnWeatherCityInputChanged(object sender, TextChangedEventArgs e)
    {
        WeatherCityPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityInputBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWeatherCityInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            _ = ApplyWeatherCityQueryAsync(WeatherCityInputBox.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            WeatherLocationPanel.Visibility = Visibility.Collapsed;
            WeatherLocationChevron.Text = "▾";
        }
    }

    private void OnWeatherCityApplyClick(object sender, RoutedEventArgs e)
        => _ = ApplyWeatherCityQueryAsync(WeatherCityInputBox.Text);

    private void OnWeatherCityAutoClick(object sender, RoutedEventArgs e)
        => _ = ApplyWeatherCityQueryAsync(string.Empty);

    private void OnWeatherQuickCityClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string city)
        {
            WeatherCityInputBox.Text = city;
            _ = ApplyWeatherCityQueryAsync(city);
        }
    }

    private async Task ApplyWeatherCityQueryAsync(string? rawQuery)
    {
        string query = (rawQuery ?? string.Empty).Trim();
        WeatherCandidatesPanel.Children.Clear();
        WeatherCandidatesPanel.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(query))
        {
            WeatherPickerHintText.Visibility = Visibility.Collapsed;
            WeatherLocationPanel.Visibility = Visibility.Collapsed;
            WeatherLocationChevron.Text = "▾";
            WeatherDescText.Text = "自动定位中…";

            _settings = _settings with
            {
                WidgetWeatherCity = string.Empty,
                WidgetWeatherLatitude = null,
                WidgetWeatherLongitude = null
            };
            _lastAppliedWeatherCity = string.Empty;
            _lastAppliedWeatherLat = null;
            _lastAppliedWeatherLon = null;
            SettingsUpdated?.Invoke(_settings);
            await RefreshWeatherAsync(force: true);
            return;
        }

        WeatherPickerHintText.Text = $"正在搜索“{query}”…";
        WeatherPickerHintText.Visibility = Visibility.Visible;
        WeatherCityApplyBtn.IsEnabled = false;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            var candidates = await WeatherLocationService.SearchCitiesAsync(WeatherHttp, query, cts.Token);
            if (candidates.Count == 0)
            {
                WeatherPickerHintText.Text = $"未找到“{query}”，建议加上省/市名称（如：安徽太和县）";
                WeatherPickerHintText.Visibility = Visibility.Visible;
                return;
            }

            if (candidates.Count == 1)
            {
                await CommitWeatherCandidateAsync(candidates[0]);
                return;
            }

            // Multiple matches (e.g. different provinces/counties with the same name) -> let the user pick accurately!
            WeatherPickerHintText.Text = "找到多个地点，请点击选择准确位置：";
            WeatherPickerHintText.Visibility = Visibility.Visible;
            var roundedStyle = FindResource("RoundedGlassButtonStyle") as Style;
            foreach (var cand in candidates)
            {
                var captured = cand;
                var btn = new Button
                {
                    Content = cand.FullLabel,
                    Style = roundedStyle,
                    Padding = new Thickness(9, 4.5, 9, 4.5),
                    FontSize = 11,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                btn.SetResourceReference(Button.BackgroundProperty, "WgInnerPillBrush");
                btn.SetResourceReference(Button.ForegroundProperty, "WgFgBrush");
                btn.Click += (_, _) => _ = CommitWeatherCandidateAsync(captured);
                WeatherCandidatesPanel.Children.Add(btn);
            }
            WeatherCandidatesPanel.Visibility = Visibility.Visible;
        }
        catch
        {
            WeatherPickerHintText.Text = "网络定位失败，请检查网络连接后重试";
            WeatherPickerHintText.Visibility = Visibility.Visible;
        }
        finally
        {
            WeatherCityApplyBtn.IsEnabled = true;
        }
    }

    private async Task CommitWeatherCandidateAsync(WeatherLocationCandidate resolved)
    {
        WeatherCandidatesPanel.Children.Clear();
        WeatherCandidatesPanel.Visibility = Visibility.Collapsed;
        WeatherPickerHintText.Visibility = Visibility.Collapsed;
        WeatherLocationPanel.Visibility = Visibility.Collapsed;
        WeatherLocationChevron.Text = "▾";
        WeatherCityText.Text = resolved.DisplayName;
        WeatherDescText.Text = "获取天气中…";

        _settings = _settings with
        {
            WidgetWeatherCity = resolved.DisplayName,
            WidgetWeatherLatitude = resolved.Latitude,
            WidgetWeatherLongitude = resolved.Longitude
        };
        _lastAppliedWeatherCity = resolved.DisplayName;
        _lastAppliedWeatherLat = resolved.Latitude;
        _lastAppliedWeatherLon = resolved.Longitude;
        SettingsUpdated?.Invoke(_settings);
        await RefreshWeatherAsync(force: true);
    }

    private async Task RefreshWeatherAsync(bool force = false)
    {
        if (!_settings.WidgetWeatherEnabled) return;
        if (!force && (DateTimeOffset.UtcNow - _lastWeatherFetchUtc) < TimeSpan.FromMinutes(30)) return;
        _lastWeatherFetchUtc = DateTimeOffset.UtcNow;

        string configuredCity = (_settings.WidgetWeatherCity ?? string.Empty).Trim();
        double? configuredLat = _settings.WidgetWeatherLatitude;
        double? configuredLon = _settings.WidgetWeatherLongitude;

        try
        {
            double lat = 39.9042, lon = 116.4074;
            string city = "北京";

            if (!string.IsNullOrEmpty(configuredCity))
            {
                if (configuredLat.HasValue && configuredLon.HasValue)
                {
                    city = configuredCity;
                    lat = configuredLat.Value;
                    lon = configuredLon.Value;
                }
                else
                {
                    using var geoCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
                    var resolved = await WeatherLocationService.ResolveCityAsync(WeatherHttp, configuredCity, geoCts.Token).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        city = resolved.DisplayName;
                        lat = resolved.Latitude;
                        lon = resolved.Longitude;
                    }
                    else
                    {
                        city = configuredCity;
                    }
                }
            }
            else
            {
                using var geoCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    string geoJson = await WeatherHttp.GetStringAsync("http://ip-api.com/json/?lang=zh-CN&fields=lat,lon,city", geoCts.Token).ConfigureAwait(false);
                    using var gdoc = JsonDocument.Parse(geoJson);
                    if (gdoc.RootElement.TryGetProperty("lat", out var la) && gdoc.RootElement.TryGetProperty("lon", out var lo))
                    {
                        lat = la.GetDouble();
                        lon = lo.GetDouble();
                    }
                    if (gdoc.RootElement.TryGetProperty("city", out var ct) && !string.IsNullOrWhiteSpace(ct.GetString()))
                    {
                        city = ct.GetString()!;
                    }
                }
                catch { }
            }

            using var weatherCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            string url = WeatherForecastParser.BuildOpenMeteoUrl(lat, lon);
            string wJson = await WeatherHttp.GetStringAsync(url, weatherCts.Token).ConfigureAwait(false);
            var snapshot = WeatherForecastParser.Parse(city, wJson);
            if (snapshot is null)
            {
                throw new InvalidOperationException("Empty weather payload");
            }

            await Dispatcher.InvokeAsync(() => RenderWeatherSnapshot(snapshot));
        }
        catch
        {
            _lastWeatherFetchUtc = DateTimeOffset.MinValue; // Allow retry later
            await Dispatcher.InvokeAsync(() => WeatherDescText.Text = "离线/暂不可用");
        }
    }

    private void RenderWeatherSnapshot(WeatherForecastSnapshot s)
    {
        _lastWeatherSnapshot = s;
        if (_settings.WidgetMaterial == WidgetMaterialMode.Color)
        {
            ApplyWeatherMaterialSurface(
                Resources["WgFgBrush"] as Brush ?? Brushes.White,
                Resources["WgSubtleBrush"] as Brush ?? Brushes.LightGray,
                Resources["WgRingTrackBrush"] as Brush ?? Brushes.Gray,
                Resources["WgInnerPillBrush"] as Brush ?? Brushes.Gray);
        }
        WeatherSnapshotUpdated?.Invoke(s);

        WeatherCityText.Text = s.CityName;
        WeatherTempText.Text = $"{s.CurrentTempC}°";
        WeatherFeelsLikeText.Text = $"体感 {s.ApparentTempC}°";
        WeatherHeroIconHost.Content = WeatherIconBuilder.Create(s.ConditionKind, 36);
        WeatherDescText.Text = s.ConditionText;
        WeatherHiLoText.Text = $"最高 {s.TodayMaxC}°  最低 {s.TodayMinC}°";

        WeatherHumidityText.Text = $"{s.HumidityPercent}%";
        WeatherWindText.Text = s.WindSummary;
        WeatherPrecipText.Text = $"{s.PrecipProbabilityPercent}%";
        WeatherUvText.Text = FormatUvLabel(s.UvIndexMax);
        WeatherCard.ToolTip = string.IsNullOrEmpty(s.SunsetTime)
            ? null
            : $"{s.CityName} · 今日日落 {s.SunsetTime}";

        var rainBlue = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        rainBlue.Freeze();

        // Populate 5-hour forecast strip (DynamicResource bindings auto-adapt on Light/Dark theme switch!)
        WeatherHourlyGrid.Children.Clear();
        foreach (var h in s.Hourly)
        {
            var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var hrTxt = new TextBlock
            {
                Text = h.HourLabel,
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            hrTxt.SetResourceReference(TextBlock.ForegroundProperty, "WgWeatherSubtleBrush");
            col.Children.Add(hrTxt);

            var icon = WeatherIconBuilder.Create(h.Kind, 20);
            if (icon is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 2);
            col.Children.Add(icon);

            var tempTxt = new TextBlock
            {
                Text = $"{h.TempC}°",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            tempTxt.SetResourceReference(TextBlock.ForegroundProperty, "WgWeatherFgBrush");
            col.Children.Add(tempTxt);
            if (h.PrecipProbability >= 20)
            {
                col.Children.Add(new TextBlock
                {
                    Text = $"{h.PrecipProbability}%",
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = rainBlue,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            WeatherHourlyGrid.Children.Add(col);
        }

        // Populate 3-day forecast rows with macOS-style temperature range bar
        WeatherDailyPanel.Children.Clear();
        if (s.Daily.Count > 0)
        {
            int globalMin = s.Daily.Min(d => d.MinTempC);
            int globalMax = s.Daily.Max(d => d.MaxTempC);
            double span = Math.Max(1.0, globalMax - globalMin);

            var barGradient = new LinearGradientBrush(
                Color.FromRgb(0x38, 0xBD, 0xF8),
                Color.FromRgb(0xFF, 0x9F, 0x0A),
                0);
            barGradient.Freeze();

            foreach (var d in s.Daily)
            {
                var row = new Grid { Margin = new Thickness(0, 2.5, 0, 2.5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

                var dayTxt = new TextBlock
                {
                    Text = d.DayLabel,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                dayTxt.SetResourceReference(TextBlock.ForegroundProperty, "WgWeatherFgBrush");
                Grid.SetColumn(dayTxt, 0);
                row.Children.Add(dayTxt);

                var dIcon = WeatherIconBuilder.Create(d.Kind, 16);
                if (dIcon is FrameworkElement dfe)
                {
                    dfe.HorizontalAlignment = HorizontalAlignment.Center;
                    dfe.VerticalAlignment = VerticalAlignment.Center;
                }
                Grid.SetColumn(dIcon, 1);
                row.Children.Add(dIcon);

                var minTxt = new TextBlock
                {
                    Text = $"{d.MinTempC}°",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                minTxt.SetResourceReference(TextBlock.ForegroundProperty, "WgWeatherSubtleBrush");
                Grid.SetColumn(minTxt, 2);
                row.Children.Add(minTxt);

                // macOS temperature range pill bar
                const double trackWidth = 100.0;
                double leftFrac = Math.Clamp((d.MinTempC - globalMin) / span, 0.0, 0.85);
                double widthFrac = Math.Clamp((d.MaxTempC - d.MinTempC) / span, 0.15, 1.0 - leftFrac);
                var barHost = new Grid { Height = 4.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
                var trackBar = new Border { CornerRadius = new CornerRadius(2.25) };
                trackBar.SetResourceReference(Border.BackgroundProperty, "WgWeatherTrackBrush");
                barHost.Children.Add(trackBar);
                var fillGrid = new Grid();
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, leftFrac * trackWidth), GridUnitType.Star) });
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(12, widthFrac * trackWidth), GridUnitType.Star) });
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, (1.0 - leftFrac - widthFrac) * trackWidth), GridUnitType.Star) });
                var fillPill = new Border { CornerRadius = new CornerRadius(2.25), Background = barGradient };
                Grid.SetColumn(fillPill, 1);
                fillGrid.Children.Add(fillPill);
                barHost.Children.Add(fillGrid);
                Grid.SetColumn(barHost, 3);
                row.Children.Add(barHost);

                var maxTxt = new TextBlock
                {
                    Text = $"{d.MaxTempC}°",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                maxTxt.SetResourceReference(TextBlock.ForegroundProperty, "WgWeatherFgBrush");
                Grid.SetColumn(maxTxt, 4);
                row.Children.Add(maxTxt);

                WeatherDailyPanel.Children.Add(row);
            }
        }
    }

    private static string FormatUvLabel(double uv) => uv switch
    {
        < 3 => $"{uv:0} 弱",
        < 6 => $"{uv:0} 中",
        < 8 => $"{uv:0} 强",
        _ => $"{uv:0} 极强"
    };

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && lParam != 0)
        {
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.hwndInsertAfter = _raisedForShowDesktop ? HWND_TOP : HWND_BOTTOM;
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

    private static bool IsDesktopWallpaperVisibleAt(int screenX, int screenY)
    {
        nint h = WindowFromPoint(new POINT { X = screenX, Y = screenY });
        if (h == 0) return false;
        nint root = GetAncestor(h, 2 /* GA_ROOT */);
        if (root != 0) h = root;
        var sb = new System.Text.StringBuilder(64);
        int len = GetClassNameW(h, sb, sb.Capacity);
        if (len <= 0) return false;
        string cls = sb.ToString();
        return string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cls, "SysListView32", StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hWnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
