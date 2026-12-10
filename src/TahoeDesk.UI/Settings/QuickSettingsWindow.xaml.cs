using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Settings;

public partial class QuickSettingsWindow : Window
{
    private readonly Action<GlassSettings> _onUpdated;
    private readonly Action _onRestoreAndExit;
    private readonly Func<string?>? _onExportDiagnostics;
    private readonly Action<string>? _onQuickCommand;
    private readonly Func<(int Total, int Added)>? _onImportTaskbarPins;
    private GlassSettings _current;
    private bool _loading = true;

    public QuickSettingsWindow(
        GlassSettings settings,
        DxgiBackdropSampler sampler,
        bool isDarkMode,
        Action<GlassSettings> onUpdated,
        Action onRestoreAndExit,
        Func<string?>? onExportDiagnostics = null,
        Action<string>? onQuickCommand = null,
        Func<(int Total, int Added)>? onImportTaskbarPins = null)
    {
        _ = sampler;
        InitializeComponent();
        _current = settings;
        _onUpdated = onUpdated;
        _onRestoreAndExit = onRestoreAndExit;
        _onExportDiagnostics = onExportDiagnostics;
        _onQuickCommand = onQuickCommand;
        _onImportTaskbarPins = onImportTaskbarPins;

        WindowInteropHelperEx.SetUnifiedShellCardOpacity(settings.WindowOpacity);
        ApplyWindowTheme(isDarkMode);

        SelectComboByTag(ThemeCombo, settings.Theme.ToString());
        SelectComboByTag(OpacityCombo, settings.OpacityPreset.ToString());
        double clampedWinOpacity = Math.Clamp(settings.WindowOpacity, 0.45, 1.0);
        WindowOpacitySlider.Value = clampedWinOpacity;
        WindowOpacityValueText.Text = $"{Math.Round(clampedWinOpacity * 100)}%";
        SelectComboByTag(GlassTintCombo, settings.GlassTint.ToString());
        SelectComboByTag(AutoHideCombo, settings.DockAutoHide.ToString());
        MenuBarBgCheck.IsChecked = settings.ShowMenuBarBackground;
        DynamicIslandCheck.IsChecked = settings.EnableDynamicIsland;
        ClipboardHistoryCheck.IsChecked = settings.EnableClipboardHistory;
        FileShelfCheck.IsChecked = settings.EnableFileShelf;
        WindowTilingCheck.IsChecked = settings.EnableWindowTiling;
        QuickLookCheck.IsChecked = settings.EnableQuickLook;
        StandByCheck.IsChecked = settings.EnableStandByScreenSaver;
        SelectComboByTag(StandByMinutesCombo, settings.StandByIdleMinutes.ToString());
        IconSizeSlider.Value = settings.DockIconSize;
        MagnificationCheck.IsChecked = settings.DockMagnificationEnabled;
        MagScaleSlider.Value = settings.DockMagnificationScale;
        HarmonizeIconsCheck.IsChecked = settings.HarmonizeDockIcons;
        RecentAppsCheck.IsChecked = settings.ShowRecentApps;
        WinKeyLaunchpadCheck.IsChecked = settings.InterceptWinKeyForLaunchpad;
        WinNumberDockCheck.IsChecked = settings.EnableWinNumberDockHotkeys;
        DockPreviewCheck.IsChecked = settings.EnableDockWindowPreview;
        ShowVolumeHudCheck.IsChecked = settings.ShowVolumeHud;
        DesktopWidgetsCheck.IsChecked = settings.ShowDesktopWidgets;
        WidgetClockCheck.IsChecked = settings.WidgetClockEnabled;
        WidgetSystemCheck.IsChecked = settings.WidgetSystemMonitorEnabled;
        WidgetNotesCheck.IsChecked = settings.WidgetNotesEnabled;
        WidgetNowPlayingCheck.IsChecked = settings.WidgetNowPlayingEnabled;
        WidgetTodoCheck.IsChecked = settings.WidgetTodoEnabled;
        WidgetPomodoroCheck.IsChecked = settings.WidgetPomodoroEnabled;
        WidgetWeatherCheck.IsChecked = settings.WidgetWeatherEnabled;
        WeatherCityBox.Text = settings.WidgetWeatherCity ?? string.Empty;
        WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        MacAppSwitcherCheck.IsChecked = settings.EnableMacAppSwitcher;
        SelectComboByTag(HotCornerTLCombo, settings.HotCornerTopLeft.ToString());
        SelectComboByTag(HotCornerTRCombo, settings.HotCornerTopRight.ToString());
        SelectComboByTag(HotCornerBLCombo, settings.HotCornerBottomLeft.ToString());
        SelectComboByTag(HotCornerBRCombo, settings.HotCornerBottomRight.ToString());
        SelectComboByTag(HotCornerDelayCombo, settings.HotCornerDelayMs.ToString());
        SelectComboByTag(LaunchpadColsCombo, settings.LaunchpadColumns.ToString());
        SelectComboByTag(LaunchpadRowsCombo, settings.LaunchpadRows.ToString());
        SelectComboByTag(NotificationDurationCombo, settings.NotificationDurationSeconds.ToString());
        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
        VersionFooterText.Text = $"TahoeDesk v{DiagnosticsReportBuilder.AppVersion} · Liquid Glass Desktop Shell";
        _loading = false;

        MouseLeftButtonDown += (_, _) =>
        {
            try { DragMove(); } catch { }
        };
    }

    /// <summary>
    /// Keeps _current synced with runtime mutations (e.g., dragging Desktop Widgets or pinning Dock apps)
    /// so toggling checkboxes in an open Settings window never reverts widget position or notes!
    /// </summary>
    public void SyncExternalSettings(GlassSettings latest)
    {
        _current = latest;
        string city = latest.WidgetWeatherCity ?? string.Empty;
        if (!string.Equals(WeatherCityBox.Text, city, StringComparison.Ordinal))
        {
            _loading = true;
            WeatherCityBox.Text = city;
            WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(city) ? Visibility.Visible : Visibility.Collapsed;
            _loading = false;
        }
    }

    private void ApplyWindowTheme(bool isDarkMode)
    {
        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        WindowInteropHelperEx.ApplyUnifiedShellCard(ShellCard, isDarkMode);
        Resources["SettingsFgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        Resources["SettingsSubtleBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x12, 0x13, 0x18));
        Resources["SettingsCardBgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
        Resources["SettingsCardBorderBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x20, 0x00, 0x00, 0x00));
        Resources["SettingsCloseBgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x00, 0x00, 0x00));
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void OnComboDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo && combo.Template?.FindName("PART_Popup", combo) is Popup popup)
        {
            WindowInteropHelperEx.ExcludeVisualFromCapture(popup.Child);
        }
    }

    private void OnSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var theme = Enum.TryParse<ThemeMode>((ThemeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var t) ? t : _current.Theme;
        var opacity = Enum.TryParse<GlassOpacityPreset>((OpacityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var o) ? o : _current.OpacityPreset;
        var glassTint = Enum.TryParse<GlassTintStyle>((GlassTintCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var gt) ? gt : _current.GlassTint;
        int standByMin = int.TryParse((StandByMinutesCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int sm) ? sm : _current.StandByIdleMinutes;
        var autoHide = Enum.TryParse<DockAutoHideMode>((AutoHideCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var a) ? a : _current.DockAutoHide;
        int lpCols = int.TryParse((LaunchpadColsCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int c) ? c : _current.LaunchpadColumns;
        int lpRows = int.TryParse((LaunchpadRowsCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int r) ? r : _current.LaunchpadRows;
        int notifSec = int.TryParse((NotificationDurationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ns) ? ns : _current.NotificationDurationSeconds;
        var hcTL = Enum.TryParse<HotCornerAction>((HotCornerTLCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var tl) ? tl : _current.HotCornerTopLeft;
        var hcTR = Enum.TryParse<HotCornerAction>((HotCornerTRCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var tr) ? tr : _current.HotCornerTopRight;
        var hcBL = Enum.TryParse<HotCornerAction>((HotCornerBLCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var bl) ? bl : _current.HotCornerBottomLeft;
        var hcBR = Enum.TryParse<HotCornerAction>((HotCornerBRCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var br) ? br : _current.HotCornerBottomRight;
        int hcDelay = int.TryParse((HotCornerDelayCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int hd) ? hd : _current.HotCornerDelayMs;

        double winOpacity = Math.Round(Math.Clamp(WindowOpacitySlider.Value, 0.45, 1.0), 2);
        WindowOpacityValueText.Text = $"{Math.Round(winOpacity * 100)}%";

        _current = _current with
        {
            Theme = theme,
            OpacityPreset = opacity,
            GlassTint = glassTint,
            WindowOpacity = winOpacity,
            ShowMenuBarBackground = MenuBarBgCheck.IsChecked == true,
            EnableDynamicIsland = DynamicIslandCheck.IsChecked == true,
            EnableClipboardHistory = ClipboardHistoryCheck.IsChecked == true,
            EnableFileShelf = FileShelfCheck.IsChecked == true,
            EnableWindowTiling = WindowTilingCheck.IsChecked == true,
            EnableQuickLook = QuickLookCheck.IsChecked == true,
            EnableStandByScreenSaver = StandByCheck.IsChecked == true,
            StandByIdleMinutes = standByMin,
            DockIconSize = (int)Math.Round(IconSizeSlider.Value),
            DockMagnificationEnabled = MagnificationCheck.IsChecked == true,
            DockMagnificationScale = Math.Round(MagScaleSlider.Value, 2),
            DockAutoHide = autoHide,
            HarmonizeDockIcons = HarmonizeIconsCheck.IsChecked == true,
            ShowRecentApps = RecentAppsCheck.IsChecked == true,
            InterceptWinKeyForLaunchpad = WinKeyLaunchpadCheck.IsChecked == true,
            EnableWinNumberDockHotkeys = WinNumberDockCheck.IsChecked == true,
            EnableDockWindowPreview = DockPreviewCheck.IsChecked == true,
            ShowVolumeHud = ShowVolumeHudCheck.IsChecked == true,
            ShowDesktopWidgets = DesktopWidgetsCheck.IsChecked == true,
            WidgetClockEnabled = WidgetClockCheck.IsChecked == true,
            WidgetSystemMonitorEnabled = WidgetSystemCheck.IsChecked == true,
            WidgetNotesEnabled = WidgetNotesCheck.IsChecked == true,
            WidgetNowPlayingEnabled = WidgetNowPlayingCheck.IsChecked == true,
            WidgetTodoEnabled = WidgetTodoCheck.IsChecked == true,
            WidgetPomodoroEnabled = WidgetPomodoroCheck.IsChecked == true,
            WidgetWeatherEnabled = WidgetWeatherCheck.IsChecked == true,
            EnableMacAppSwitcher = MacAppSwitcherCheck.IsChecked == true,
            HotCornerTopLeft = hcTL,
            HotCornerTopRight = hcTR,
            HotCornerBottomLeft = hcBL,
            HotCornerBottomRight = hcBR,
            HotCornerDelayMs = hcDelay,
            LaunchpadColumns = lpCols,
            LaunchpadRows = lpRows,
            NotificationDurationSeconds = notifSec
        };

        bool resolvedDark = theme switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => WindowInteropHelperEx.IsSystemDarkTheme()
        };

        WindowInteropHelperEx.SetUnifiedShellCardOpacity(winOpacity);
        ApplyWindowTheme(resolvedDark);
        _onUpdated(_current);
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            AutoStartService.SetEnabled(AutoStartCheck.IsChecked == true, exePath);
        }
    }

    private void OnExportDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        string? savedPath = _onExportDiagnostics?.Invoke();
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            DiagStatusText.Text = $"已导出至桌面：{System.IO.Path.GetFileName(savedPath)}";
        }
        else
        {
            DiagStatusText.Text = "导出失败，请重试";
        }
    }

    private void OnToggleDesktopIconsClick(object sender, RoutedEventArgs e)
        => _onQuickCommand?.Invoke("cmd:toggle-desktop-icons");

    private void OnPreviewStandByClick(object sender, RoutedEventArgs e)
        => _onQuickCommand?.Invoke("cmd:standby-clock");

    private void OnImportTaskbarPinsClick(object sender, RoutedEventArgs e)
    {
        if (_onImportTaskbarPins is null) return;
        var (total, added) = _onImportTaskbarPins();
        TaskbarImportStatusText.Text = added > 0
            ? $"已新增导入 {added} 个任务栏固定应用"
            : (total > 0 ? $"任务栏 {total} 个固定应用已在程序坞中" : "未检测到 Windows 任务栏固定应用");
    }

    private static readonly System.Net.Http.HttpClient SettingsWeatherHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private void OnWeatherCityBoxChanged(object sender, TextChangedEventArgs e)
    {
        WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWeatherCityBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Return)
        {
            e.Handled = true;
            _ = ApplySettingsWeatherCityAsync(WeatherCityBox.Text);
        }
    }

    private void OnApplyWeatherCityClick(object sender, RoutedEventArgs e)
        => _ = ApplySettingsWeatherCityAsync(WeatherCityBox.Text);

    private void OnAutoWeatherCityClick(object sender, RoutedEventArgs e)
    {
        WeatherCityBox.Text = string.Empty;
        _ = ApplySettingsWeatherCityAsync(string.Empty);
    }

    private async System.Threading.Tasks.Task ApplySettingsWeatherCityAsync(string? rawQuery)
    {
        string query = (rawQuery ?? string.Empty).Trim();
        WeatherCityCandidatesPanel.Children.Clear();
        WeatherCityCandidatesPanel.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(query))
        {
            _current = _current with
            {
                WidgetWeatherCity = string.Empty,
                WidgetWeatherLatitude = null,
                WidgetWeatherLongitude = null
            };
            WeatherCityStatusText.Text = "已恢复自动定位";
            WeatherCityStatusText.Visibility = Visibility.Visible;
            _onUpdated(_current);
            return;
        }

        ApplyWeatherCityBtn.IsEnabled = false;
        WeatherCityStatusText.Text = $"正在查询“{query}”…";
        WeatherCityStatusText.Visibility = Visibility.Visible;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            var candidates = await WeatherLocationService.SearchCitiesAsync(SettingsWeatherHttp, query, cts.Token);
            if (candidates.Count == 0)
            {
                WeatherCityStatusText.Text = $"未找到“{query}”，建议加上省/市名称（如：安徽太和县）";
                return;
            }

            if (candidates.Count == 1)
            {
                CommitSettingsWeatherCandidate(candidates[0]);
                return;
            }

            WeatherCityStatusText.Text = "找到多个地点，请点击选择准确位置：";
            var roundedStyle = FindResource("RoundedGlassButtonStyle") as Style;
            foreach (var cand in candidates)
            {
                var captured = cand;
                var btn = new Button
                {
                    Content = cand.FullLabel,
                    Style = roundedStyle,
                    Padding = new Thickness(9, 4, 9, 4),
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 6, 5)
                };
                btn.SetResourceReference(Button.BackgroundProperty, "SettingsCloseBgBrush");
                btn.SetResourceReference(Button.ForegroundProperty, "SettingsFgBrush");
                btn.Click += (_, _) => CommitSettingsWeatherCandidate(captured);
                WeatherCityCandidatesPanel.Children.Add(btn);
            }
            WeatherCityCandidatesPanel.Visibility = Visibility.Visible;
        }
        catch
        {
            WeatherCityStatusText.Text = "网络查询失败，请检查网络连接后重试";
        }
        finally
        {
            ApplyWeatherCityBtn.IsEnabled = true;
        }
    }

    private void CommitSettingsWeatherCandidate(WeatherLocationCandidate resolved)
    {
        WeatherCityCandidatesPanel.Children.Clear();
        WeatherCityCandidatesPanel.Visibility = Visibility.Collapsed;
        _current = _current with
        {
            WidgetWeatherCity = resolved.DisplayName,
            WidgetWeatherLatitude = resolved.Latitude,
            WidgetWeatherLongitude = resolved.Longitude
        };
        WeatherCityBox.Text = resolved.DisplayName;
        WeatherCityStatusText.Text = $"已切换至：{resolved.FullLabel}";
        WeatherCityStatusText.Visibility = Visibility.Visible;
        _onUpdated(_current);
    }

    private void OnRestoreAndExitClick(object sender, RoutedEventArgs e)
    {
        Close();
        _onRestoreAndExit();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
