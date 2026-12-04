using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWCP_ROUND = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Real-time Win11 Acrylic glass!

    private readonly Action<GlassSettings> _onUpdated;
    private readonly Action _onRestoreAndExit;
    private readonly Func<string?>? _onExportDiagnostics;
    private readonly Action<string>? _onQuickCommand;
    private GlassSettings _current;
    private bool _isDarkMode;
    private nint _selfHwnd;
    private bool _loading = true;

    public QuickSettingsWindow(
        GlassSettings settings,
        DxgiBackdropSampler sampler,
        bool isDarkMode,
        Action<GlassSettings> onUpdated,
        Action onRestoreAndExit,
        Func<string?>? onExportDiagnostics = null,
        Action<string>? onQuickCommand = null)
    {
        _ = sampler;
        InitializeComponent();
        _current = settings;
        _isDarkMode = isDarkMode;
        _onUpdated = onUpdated;
        _onRestoreAndExit = onRestoreAndExit;
        _onExportDiagnostics = onExportDiagnostics;
        _onQuickCommand = onQuickCommand;

        ApplyWindowTheme(isDarkMode);

        SelectComboByTag(ThemeCombo, settings.Theme.ToString());
        SelectComboByTag(OpacityCombo, settings.OpacityPreset.ToString());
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
        StageManagerCheck.IsChecked = settings.EnableStageManager;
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

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            ApplyDwmAcrylic(_isDarkMode);
        };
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
    }

    private void ApplyWindowTheme(bool isDarkMode)
    {
        _isDarkMode = isDarkMode;
        ApplyDwmAcrylic(isDarkMode);

        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        RootBackdropGrid.Background = Frozen(
            isDarkMode ? Color.FromArgb(0x36, 0x18, 0x1A, 0x22) : Color.FromArgb(0x46, 0xF8, 0xFA, 0xFF));
        Resources["SettingsFgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        Resources["SettingsSubtleBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x12, 0x13, 0x18));
        Resources["SettingsCardBgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8A, 0xFF, 0xFF, 0xFF));
        Resources["SettingsCardBorderBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
        Resources["SettingsCloseBgBrush"] = Frozen(
            isDarkMode ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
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

        _current = _current with
        {
            Theme = theme,
            OpacityPreset = opacity,
            GlassTint = glassTint,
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
            EnableStageManager = StageManagerCheck.IsChecked == true,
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

    private void OnRestoreAndExitClick(object sender, RoutedEventArgs e)
    {
        Close();
        _onRestoreAndExit();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
}
