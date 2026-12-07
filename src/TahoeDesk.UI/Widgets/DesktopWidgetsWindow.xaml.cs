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
    private static readonly nint HWND_BOTTOM = new(1);

    private sealed class TodoEntry
    {
        public string Text { get; set; } = string.Empty;
        public bool Done { get; set; }
    }

    private static readonly HttpClient WeatherHttp = new() { Timeout = TimeSpan.FromSeconds(6) };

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

    public DesktopWidgetsWindow(MonitorContext monitor, DxgiBackdropSampler sampler, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;
        InitializeComponent();

        CalGlass.AttachSampler(sampler);
        ClockGlass.AttachSampler(sampler);
        SystemGlass.AttachSampler(sampler);
        NotesGlass.AttachSampler(sampler);
        NowPlayingGlass.AttachSampler(sampler);
        TodoGlass.AttachSampler(sampler);
        PomodoroGlass.AttachSampler(sampler);
        WeatherGlass.AttachSampler(sampler);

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
            CalGlass.Dispose();
            ClockGlass.Dispose();
            SystemGlass.Dispose();
            NotesGlass.Dispose();
            NowPlayingGlass.Dispose();
            TodoGlass.Dispose();
            PomodoroGlass.Dispose();
            WeatherGlass.Dispose();
        };

        ApplySettings(monitor, settings, isDarkMode);
    }

    public event Action<GlassSettings>? SettingsUpdated;
    public event Action? PomodoroCompleted;

    public void ApplySettings(MonitorContext monitor, GlassSettings settings, bool isDarkMode)
    {
        _monitor = monitor;
        _settings = settings;

        ClockCard.Visibility = settings.WidgetClockEnabled ? Visibility.Visible : Visibility.Collapsed;
        SystemCard.Visibility = settings.WidgetSystemMonitorEnabled ? Visibility.Visible : Visibility.Collapsed;
        NotesCard.Visibility = settings.WidgetNotesEnabled ? Visibility.Visible : Visibility.Collapsed;
        NowPlayingCard.Visibility = settings.WidgetNowPlayingEnabled ? Visibility.Visible : Visibility.Collapsed;
        TodoCard.Visibility = settings.WidgetTodoEnabled ? Visibility.Visible : Visibility.Collapsed;
        PomodoroCard.Visibility = settings.WidgetPomodoroEnabled ? Visibility.Visible : Visibility.Collapsed;
        WeatherCard.Visibility = settings.WidgetWeatherEnabled ? Visibility.Visible : Visibility.Collapsed;

        CalGlass.OpacityPreset = settings.OpacityPreset;
        ClockGlass.OpacityPreset = settings.OpacityPreset;
        SystemGlass.OpacityPreset = settings.OpacityPreset;
        NotesGlass.OpacityPreset = settings.OpacityPreset;
        NowPlayingGlass.OpacityPreset = settings.OpacityPreset;
        TodoGlass.OpacityPreset = settings.OpacityPreset;
        PomodoroGlass.OpacityPreset = settings.OpacityPreset;
        WeatherGlass.OpacityPreset = settings.OpacityPreset;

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
                _ = RefreshWeatherAsync();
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
        NowPlayingGlass.IsDarkMode = isDark;
        TodoGlass.IsDarkMode = isDark;
        PomodoroGlass.IsDarkMode = isDark;
        WeatherGlass.IsDarkMode = isDark;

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

    private async Task RefreshMediaWidgetAsync()
    {
        if (!IsVisible || !_settings.WidgetNowPlayingEnabled) return;
        var info = await _mediaService.GetCurrentMediaAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (info.HasMedia)
            {
                WgMediaTitle.Text = info.Title;
                WgMediaArtist.Text = string.IsNullOrWhiteSpace(info.Artist) ? "正在播放" : info.Artist;
                WgMediaPlayBtn.Content = info.IsPlaying ? "⏸" : "▶";
                UpdateMediaArt(info.ThumbnailBytes);
            }
            else
            {
                WgMediaTitle.Text = "暂无媒体播放";
                WgMediaArtist.Text = "打开播放器自动同步";
                WgMediaPlayBtn.Content = "▶";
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

    private async Task RefreshWeatherAsync()
    {
        if (!_settings.WidgetWeatherEnabled) return;
        if ((DateTimeOffset.UtcNow - _lastWeatherFetchUtc) < TimeSpan.FromMinutes(30)) return;
        _lastWeatherFetchUtc = DateTimeOffset.UtcNow;

        try
        {
            double lat = 39.9042, lon = 116.4074;
            string city = "北京";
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

            using var weatherCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            string url = $"https://api.open-meteo.com/v1/forecast?latitude={lat:0.####}&longitude={lon:0.####}&current=temperature_2m,weather_code&timezone=auto";
            string wJson = await WeatherHttp.GetStringAsync(url, weatherCts.Token).ConfigureAwait(false);
            using var wdoc = JsonDocument.Parse(wJson);
            var cur = wdoc.RootElement.GetProperty("current");
            double temp = cur.GetProperty("temperature_2m").GetDouble();
            int code = cur.GetProperty("weather_code").GetInt32();
            (string emoji, string desc) = MapWeatherCode(code);

            await Dispatcher.InvokeAsync(() =>
            {
                WeatherCityText.Text = city;
                WeatherTempText.Text = $"{Math.Round(temp)}°";
                WeatherEmojiText.Text = emoji;
                WeatherDescText.Text = desc;
            });
        }
        catch
        {
            _lastWeatherFetchUtc = DateTimeOffset.MinValue; // Allow retry later
            await Dispatcher.InvokeAsync(() => WeatherDescText.Text = "离线/暂不可用");
        }
    }

    private static (string Emoji, string Desc) MapWeatherCode(int code) => code switch
    {
        0 => ("☀", "晴朗"),
        1 or 2 => ("⛅", "多云"),
        3 => ("☁", "阴天"),
        45 or 48 => ("🌫", "有雾"),
        51 or 53 or 55 or 61 or 63 or 65 or 80 or 81 or 82 => ("🌧", "降雨"),
        71 or 73 or 75 or 85 or 86 => ("❄", "降雪"),
        95 or 96 or 99 => ("⛈", "雷阵雨"),
        _ => ("🌤", "温和")
    };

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
